using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.StandardWebhooks.Tests;
using Schemata.Push.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.StandardWebhooks.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ManagedStandardWebhookShould
{
    [Fact]
    public async Task A_Local_Verification_Admission_Error_Does_Not_Pause_A_Verified_Endpoint() {
        using var key = StandardWebhookHmacKey.FromEncodedSecret("current", WebhookVectors.Secret);
        var keys = new StandardWebhookKeySet(Guid.NewGuid(), key, []);
        var reads = 0;
        var failSecondLookup = false;
        var challenges = 0;
        var business = 0;
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (context.Request.Headers.TryGetValue("webhook-challenge", out var challenge)) {
                Interlocked.Increment(ref challenges);
                context.Response.Headers["webhook-challenge-response"] = await StandardWebhookVerificationShould.ProofAsync(key, challenge.ToString());
            } else {
                Interlocked.Increment(ref business);
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var source = new Mock<IStandardWebhookKeys>();
        source.Setup(value => value.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>())).Returns(() =>
            failSecondLookup && Interlocked.Increment(ref reads) == 2
                ? ValueTask.FromException<StandardWebhookKeySet?>(new InvalidOperationException("external key source offline"))
                : ValueTask.FromResult<StandardWebhookKeySet?>(keys));
        var observer = new Mock<IStandardWebhookPauseObserver>();
        using var http = peer.CreateClient();
        await using var host = await StandardWebhookVerificationShould.StartAsync(http, services => {
            services.AddSingleton(source.Object);
            services.AddSingleton(observer.Object);
        });
        var endpoint = await StandardWebhookVerificationShould.EnrollAsync(host, peer.Address);
        Assert.Equal(PushVerificationStatus.Verified, (await StandardWebhookVerificationShould.VerifyAsync(host, endpoint)).Status);
        failSecondLookup = true;

        var result = await StandardWebhookVerificationShould.VerifyAsync(host, endpoint);

        Assert.Equal(PushVerificationStatus.Deferred, result.Status);
        Assert.Equal("verification-admission-failed", result.Reason);
        Assert.Equal(1, challenges);
        observer.Verify(value => value.PausedAsync(endpoint, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(TransportStatus.Accepted, (await StandardWebhookVerificationShould.SendAsync(host, endpoint)).Result.Status);
        Assert.Equal(1, business);
    }

    [Theory]
    [InlineData(StatusCodes.Status410Gone, false)]
    [InlineData(StatusCodes.Status503ServiceUnavailable, false)]
    [InlineData(StatusCodes.Status410Gone, true)]
    public async Task An_External_Rotation_Requires_A_New_Proof_And_Makes_Old_Negative_Evidence_Stale(int status, bool canceled) {
        using var previous = StandardWebhookHmacKey.FromEncodedSecret("previous", WebhookVectors.Secret);
        var secret = "external-rotation-test-secret"u8.ToArray();
        using var next = new StandardWebhookHmacKey("current", secret);
        var current = new StandardWebhookKeySet(Guid.NewGuid(), previous, []);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var challenges = 0;
        var posts = new List<(string Id, string Timestamp, string Signature)>();
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (context.Request.Headers.TryGetValue("webhook-challenge", out var challenge)) {
                var number = Interlocked.Increment(ref challenges);
                if (number == 2) {
                    arrived.TrySetResult();
                    await finish.Task.WaitAsync(context.RequestAborted);
                    context.Response.StatusCode = status;
                    if (canceled) await WebhookResponseServer.WriteUnavailableBodyAsync(context, "declared");
                    return;
                }
                context.Response.Headers["webhook-challenge-response"] = await StandardWebhookVerificationShould.ProofAsync(
                    number == 1 ? previous : next, challenge.ToString());
            } else {
                posts.Add((context.Request.Headers["webhook-id"].ToString(), context.Request.Headers["webhook-timestamp"].ToString(),
                    context.Request.Headers["webhook-signature"].ToString()));
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var source = new Mock<IStandardWebhookKeys>();
        source.Setup(value => value.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Volatile.Read(ref current));
        var observer = new Mock<IStandardWebhookPauseObserver>();
        using var http = peer.CreateClient(concurrency: 2, acquireTimeout: TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        using var boundary = new BodyInterruptingHandler(http, cancellation, canceled);
        await using var host = await StandardWebhookVerificationShould.StartAsync(ManagedPushHost.HttpFactory(boundary), services => {
            services.AddSingleton(source.Object);
            services.AddSingleton(observer.Object);
        });
        var endpoint = await StandardWebhookVerificationShould.EnrollAsync(host, peer.Address);
        Assert.Equal(PushVerificationStatus.Verified, (await StandardWebhookVerificationShould.VerifyAsync(host, endpoint)).Status);
        await using var verification = host.Services.CreateAsyncScope();
        var pending = verification.ServiceProvider.GetRequiredService<StandardWebhookVerification>().VerifyAsync(endpoint, cancellation.Token).AsTask();
        try {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Volatile.Write(ref current, new(Guid.NewGuid(), next, []));
            var beforeProof = await StandardWebhookVerificationShould.SendAsync(host, endpoint);
            Assert.Equal(TransportStatus.Skipped, beforeProof.Result.Status);
            Assert.Equal("endpoint-verification-pending", beforeProof.Result.Reason);
            Assert.Null(beforeProof.Attempt);
            Assert.Empty(posts);
            finish.TrySetResult();

            if (canceled) {
                var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(cancellation.Token, error.CancellationToken);
            } else {
                Assert.Equal(PushVerificationStatus.Stale, (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            }
            observer.Verify(value => value.PausedAsync(endpoint, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.Equal(PushVerificationStatus.Verified, (await StandardWebhookVerificationShould.VerifyAsync(host, endpoint)).Status);
            Assert.Equal(TransportStatus.Accepted, (await StandardWebhookVerificationShould.SendAsync(host, endpoint)).Result.Status);
            var post = Assert.Single(posts);
            Assert.Equal("order", post.Id);
            var signed = Encoding.UTF8.GetBytes($"order.{post.Timestamp}.{{}}");
            Assert.Equal("v1," + Convert.ToBase64String(HMACSHA256.HashData(secret, signed)), post.Signature);
            Assert.Equal(3, challenges);
        } finally {
            finish.TrySetResult();
        }
    }

    [Theory]
    [InlineData("extra", true)]
    [InlineData("replace-protocol", false)]
    [InlineData("unavailable", false)]
    public async Task Add_Only_Application_Signature_Headers_At_Final_Preparation(string behavior, bool sent) {
        var posts = new List<(string? ProtocolSignature, string? ApplicationSignature)>();
        await using var peer = await WebhookResponseServer.StartAsync(context => {
            posts.Add((context.Request.Headers["webhook-signature"].ToString(), context.Request.Headers["signature"].ToString()));
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        using var http = peer.CreateClient();
        var signer = new Mock<IPushHttpSigner>(MockBehavior.Strict);
        signer.Setup(value => value.SignAsync(peer.Address, It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<DateTimeOffset>(),
                                             It.IsAny<CancellationToken>()))
              .ReturnsAsync((Uri _, ReadOnlyMemory<byte> bytes, DateTimeOffset _, CancellationToken _) => behavior switch {
                  "extra" => new Dictionary<string, string> { ["signature"] = Convert.ToHexString(SHA256.HashData(bytes.Span)) },
                  "replace-protocol" => new Dictionary<string, string> { ["webhook-signature"] = "replaced" },
                  _ => null,
              });
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddStandardWebhooks().UseSymmetricSigning(),
            services => {
                services.AddSingleton(ManagedPushHost.HttpFactory(http));
                services.AddKeyedSingleton<IPushHttpSigner>(StandardWebhookConstants.Provider, signer.Object);
            });
        var endpoint = await host.EnrollAsync(StandardWebhookConstants.Provider, "additional-signature", peer.Address.OriginalString,
            credentials: new() { ["whsec"] = Schemata.Push.StandardWebhooks.Tests.WebhookVectors.Secret });
        await using var scope = host.Services.CreateAsyncScope();
        var body = "{ \"amount\": 19 }\n"u8.ToArray();
        var result = Assert.IsType<PushExecuted>(await scope.ServiceProvider.GetRequiredService<IPushService>().SendAsync(new PushNotification(
            "paid-17", PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, body),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)]), PushOptions.Default)));
        var outcome = Assert.Single(result.Report.Outcomes);

        if (sent) {
            Assert.Equal(TransportStatus.Accepted, outcome.Result.Status);
            var post = Assert.Single(posts);
            Assert.StartsWith("v1,", post.ProtocolSignature);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(body)), post.ApplicationSignature);
        } else {
            Assert.Equal(TransportStatus.Rejected, Assert.IsType<PushNotSent>(outcome.Result).Status);
            Assert.Null(outcome.Attempt);
            Assert.Empty(posts);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Use_The_Managed_Key_To_Sign_The_Final_Raw_Or_Envelope_Bytes(bool envelope) {
        const string address = "https://receiver.example.test/hook?company=17";
        var secret = "customer-seventeen-signing-secret"u8.ToArray();
        var body = "{\n  \"amount\": 19\n}"u8.ToArray();
        var posts = new List<(HttpMethod Method, Uri Address, string Id, string Timestamp, string Signature, string? MediaType, byte[] Body, string[] Headers)>();
        var http = ManagedPushHost.HttpFactory(async (request, ct) => {
            posts.Add((request.Method, request.RequestUri!, Assert.Single(request.Headers.GetValues("webhook-id")),
                Assert.Single(request.Headers.GetValues("webhook-timestamp")), Assert.Single(request.Headers.GetValues("webhook-signature")),
                request.Content!.Headers.ContentType?.MediaType, await request.Content.ReadAsByteArrayAsync(ct),
                request.Headers.Select(header => header.Key).ToArray()));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });
        await using var host = await ManagedPushHost.StartAsync(schema => {
            var webhooks = schema.UsePush().AddStandardWebhooks().UseSymmetricSigning();
            if (envelope) webhooks.UseRecommendedJson();
        }, services => services.AddSingleton(http));
        var endpoint = await host.EnrollAsync(StandardWebhookConstants.Provider, "partner17", address,
            credentials: new() { ["whsec"] = "whsec_" + Convert.ToBase64String(secret) });
        await using var scope = host.Services.CreateAsyncScope();
        var result = Assert.IsType<PushExecuted>(await scope.ServiceProvider.GetRequiredService<IPushService>().SendAsync(new PushNotification(
            "paid-17", PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, body),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)], "invoice.paid"), PushOptions.Default,
            Subject: "invoices/17", Source: "/billing", OccurredAt: DateTimeOffset.UnixEpoch)));

        Assert.Equal(TransportStatus.Accepted, Assert.Single(result.Report.Outcomes).Result.Status);
        var post = Assert.Single(posts);
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal(address, post.Address.OriginalString);
        Assert.Equal("paid-17", post.Id);
        Assert.Equal("application/json", post.MediaType);
        Assert.DoesNotContain(post.Headers, header => header.StartsWith("ce-", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("WebHook-Request-Origin", post.Headers, StringComparer.OrdinalIgnoreCase);
        byte[] signatureInput = [.. Encoding.ASCII.GetBytes($"paid-17.{post.Timestamp}."), .. post.Body];
        Assert.Equal("v1," + Convert.ToBase64String(HMACSHA256.HashData(secret, signatureInput)), post.Signature);
        if (envelope) {
            using var json = JsonDocument.Parse(post.Body);
            Assert.Equal("invoice.paid", json.RootElement.GetProperty("type").GetString());
            Assert.Equal(19, json.RootElement.GetProperty("data").GetProperty("amount").GetInt32());
        } else {
            Assert.Equal(body, post.Body);
        }
    }

    private sealed class BodyInterruptingHandler(HttpMessageHandler inner, CancellationTokenSource cancellation, bool canceled)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            try {
                return await base.SendAsync(request, ct);
            } catch (PushResponseBodyException evidence) when (canceled && !cancellation.IsCancellationRequested) {
                cancellation.Cancel();
                throw new OperationCanceledException("Canceled after observing headers.", evidence, cancellation.Token);
            }
        }
    }
}
