using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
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
public sealed class StandardWebhookVerificationShould
{
    [Theory]
    [InlineData("declared", false)]
    [InlineData("streamed", false)]
    [InlineData("interrupted", false)]
    [InlineData("streamed", true)]
    [InlineData("interrupted", true)]
    public async Task Grant_Only_One_Valid_Proof_Header_And_Apply_It_To_Later_Business_Delivery(string body, bool duplicate) {
        using var key = StandardWebhookHmacKey.FromEncodedSecret("test", WebhookVectors.Secret);
        var business = 0;
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (context.Request.Headers.TryGetValue(StandardWebhookConstants.Headers.Challenge, out var value)) {
                var proof = await ProofAsync(key, value.ToString());
                context.Response.Headers.Append(StandardWebhookConstants.Headers.ChallengeResponse, proof);
                if (duplicate) context.Response.Headers.Append(StandardWebhookConstants.Headers.ChallengeResponse, proof);
                await WebhookResponseServer.WriteUnavailableBodyAsync(context, body);
            } else {
                Interlocked.Increment(ref business);
                context.Response.StatusCode = StatusCodes.Status204NoContent;
            }
        });
        using var http = peer.CreateClient();
        await using var host = await StartAsync(http);
        var endpoint = await EnrollAsync(host, peer.Address);
        Assert.Equal("endpoint-verification-pending", (await SendAsync(host, endpoint)).Result.Reason);

        var result = await VerifyAsync(host, endpoint);
        Assert.Equal(duplicate ? PushVerificationStatus.Failed : PushVerificationStatus.Verified, result.Status);
        Assert.Equal(duplicate ? "challenge-mismatch" : null, result.Reason);
        var revision = Assert.IsType<Guid>(result.Revision);
        await using (var scope = host.Services.CreateAsyncScope()) {
            var row = await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
            Assert.NotNull(row);
            Assert.Equal(revision, scope.ServiceProvider.GetRequiredService<PushBindingStateStore>().Read(row).Revision);
        }
        var post = await SendAsync(host, endpoint);
        Assert.Equal(duplicate ? TransportStatus.Skipped : TransportStatus.Accepted, post.Result.Status);
        Assert.Equal(duplicate ? null : 1, post.Attempt);
        Assert.Equal(duplicate ? 0 : 1, business);
    }

    [Theory]
    [InlineData("key-rotation")]
    [InlineData("replacement")]
    [InlineData("later-check")]
    public async Task Old_Proof_Or_Gone_Cannot_Settle_A_Newer_Revision(string change) {
        using var key = StandardWebhookHmacKey.FromEncodedSecret("test", WebhookVectors.Secret);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (context.Request.Headers.TryGetValue(StandardWebhookConstants.Headers.Challenge, out var value)) {
                var number = Interlocked.Increment(ref calls);
                if (number == 1) {
                    arrived.TrySetResult();
                    await release.Task.WaitAsync(context.RequestAborted);
                    if (change == "later-check") {
                        context.Response.StatusCode = StatusCodes.Status410Gone;
                        return;
                    }
                }
                context.Response.Headers.Append(StandardWebhookConstants.Headers.ChallengeResponse, await ProofAsync(key, value.ToString()));
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        using var http = peer.CreateClient(concurrency: 2, acquireTimeout: TimeSpan.Zero);
        await using var host = await StartAsync(http);
        var endpoint = await EnrollAsync(host, peer.Address);
        var running = VerifyAsync(host, endpoint);
        try {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await using var scope = host.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var row = await services.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
            Assert.NotNull(row);
            var manager = services.GetRequiredService<IPushSubscriptionManager>();
            var next = endpoint;
            if (change == "key-rotation") {
                await manager.RotateAsync("users/alice", endpoint.Reference, endpoint.Version, row.Timestamp,
                    new(peer.Address.OriginalString, new() { ["whsec"] = "whsec_" + Convert.ToBase64String("rotated-managed-key-24-bytes"u8) }));
            } else if (change == "replacement") {
                var replacement = await manager.RebindAsync("users/alice", endpoint.Reference, endpoint.Version, row.Timestamp,
                    new(new(peer.Address.OriginalString, new() { ["whsec"] = WebhookVectors.Secret })));
                next = endpoint with { Version = replacement.BindingVersion };
            } else {
                Assert.Equal(PushVerificationStatus.Verified, (await VerifyAsync(host, endpoint)).Status);
            }
            release.TrySetResult();
            var stale = await running;
            Assert.Equal(PushVerificationStatus.Stale, stale.Status);
            Assert.Null(stale.Revision);
            var later = await SendAsync(host, next);
            Assert.Equal(change == "later-check" ? TransportStatus.Accepted : TransportStatus.Skipped, later.Result.Status);
            Assert.Equal(change == "later-check" ? 2 : 1, calls);
        } finally {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData("current")]
    [InlineData("other-endpoint")]
    [InlineData("other-key")]
    public async Task Challenge_An_Endpoint_With_Fresh_Empty_Requests_And_Require_Its_Own_Asymmetric_Proof(string proofFor) {
        var probes = new List<(string Id, string Challenge, string? ContentType, long BodyLength)>();
        var business = 0;
        var publicKey = Convert.FromBase64String(WebhookVectors.PublicKey);
        var otherKey = (byte[])publicKey.Clone();
        otherKey[0] ^= 1;
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (context.Request.Headers.TryGetValue("webhook-challenge", out var value)) {
                using var body = new MemoryStream();
                await context.Request.Body.CopyToAsync(body, context.RequestAborted);
                var challenge = value.ToString();
                probes.Add((context.Request.Headers["webhook-id"].ToString(), challenge, context.Request.ContentType, body.Length));
                var replyId = probes.Count == 2 && proofFor == "other-endpoint" ? "different-endpoint" : WebhookVectors.EndpointId;
                var replyKey = probes.Count == 2 && proofFor == "other-key" ? otherKey : publicKey;
                context.Response.Headers["webhook-challenge-response"] = StandardWebhookChallenge.ForPublicKey(replyKey, replyId, challenge);
            } else {
                Interlocked.Increment(ref business);
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var signer = new Mock<IStandardWebhookV2aKey>(MockBehavior.Strict);
        signer.SetupGet(value => value.Id).Returns("external-signer");
        signer.SetupGet(value => value.PublicKey).Returns(publicKey);
        signer.Setup(value => value.SignPureEd25519Async(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new byte[64]);
        var source = new Mock<IStandardWebhookKeys>(MockBehavior.Strict);
        var keys = new StandardWebhookKeySet(Guid.NewGuid(), signer.Object, []);
        source.Setup(value => value.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>())).ReturnsAsync(keys);
        using var http = peer.CreateClient();
        await using var host = await ManagedPushHost.StartAsync(schema =>
            schema.UsePush().AddStandardWebhooks().UseAsymmetricSigning().UseEndpointVerification(), services => {
                services.AddSingleton(ManagedPushHost.HttpFactory(http));
                services.AddSingleton(source.Object);
            });
        var endpoint = await host.EnrollAsync(StandardWebhookConstants.Provider, WebhookVectors.EndpointId, peer.Address.OriginalString);

        Assert.Equal(PushVerificationStatus.Verified, (await VerifyAsync(host, endpoint)).Status);
        var result = await VerifyAsync(host, endpoint);
        var valid = proofFor == "current";
        Assert.Equal(valid ? PushVerificationStatus.Verified : PushVerificationStatus.Failed, result.Status);
        Assert.Equal(valid ? null : "challenge-mismatch", result.Reason);
        Assert.Equal(2, probes.Count);
        Assert.All(probes, probe => {
            Assert.StartsWith("wev_", probe.Id);
            Assert.Equal(32, Convert.FromBase64String(probe.Challenge).Length);
            Assert.Equal("application/octet-stream", probe.ContentType);
            Assert.Equal(0, probe.BodyLength);
        });
        Assert.NotEqual(probes[0].Id, probes[1].Id);
        Assert.NotEqual(probes[0].Challenge, probes[1].Challenge);
        var actual = await SendAsync(host, endpoint);
        Assert.Equal(valid ? TransportStatus.Accepted : TransportStatus.Skipped, actual.Result.Status);
        Assert.Equal(valid ? null : "endpoint-verification-paused", actual.Result.Reason);
        Assert.Equal(valid ? 1 : 0, business);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Grant_Proof_From_An_Active_Overlap_Key_And_Reject_It_After_Removal(bool overlap) {
        using var active = StandardWebhookHmacKey.FromEncodedSecret("active", WebhookVectors.Secret);
        using var secondary = StandardWebhookHmacKey.FromEncodedSecret("secondary",
            "whsec_" + Convert.ToBase64String("other-webhook-test-secret"u8));
        var keys = new StandardWebhookKeySet(Guid.NewGuid(), secondary, []);
        var source = new Mock<IStandardWebhookKeys>(MockBehavior.Strict);
        source.Setup(value => value.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => keys);
        var probes = 0;
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (context.Request.Headers.TryGetValue(StandardWebhookConstants.Headers.Challenge, out var challenge)) {
                Interlocked.Increment(ref probes);
                context.Response.Headers[StandardWebhookConstants.Headers.ChallengeResponse] = await ProofAsync(secondary, challenge.ToString());
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        using var http = peer.CreateClient();
        await using var host = await ManagedPushHost.StartAsync(schema =>
            schema.UsePush().AddStandardWebhooks().UseSymmetricSigning().UseRotation().UseEndpointVerification(), services => {
                services.AddSingleton(ManagedPushHost.HttpFactory(http));
                services.AddSingleton(source.Object);
            });
        var endpoint = await EnrollAsync(host, peer.Address);
        Assert.Equal(PushVerificationStatus.Verified, (await VerifyAsync(host, endpoint)).Status);
        keys = new StandardWebhookKeySet(Guid.NewGuid(), active, overlap ? [secondary] : []);

        var result = await VerifyAsync(host, endpoint);
        Assert.Equal(overlap ? PushVerificationStatus.Verified : PushVerificationStatus.Failed, result.Status);
        Assert.Equal(overlap ? null : "challenge-mismatch", result.Reason);
        Assert.Equal(overlap ? TransportStatus.Accepted : TransportStatus.Skipped, (await SendAsync(host, endpoint)).Result.Status);
        Assert.Equal(2, probes);
    }

    [Fact]
    public async Task Discard_A_Valid_Proof_When_The_External_Key_Is_Revoked_In_Flight() {
        using var previous = StandardWebhookHmacKey.FromEncodedSecret("old", WebhookVectors.Secret);
        using var active = StandardWebhookHmacKey.FromEncodedSecret("new", WebhookVectors.SecretTwo);
        var keys = new StandardWebhookKeySet(Guid.NewGuid(), previous, []);
        var source = new Mock<IStandardWebhookKeys>(MockBehavior.Strict);
        source.Setup(value => value.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(() => Volatile.Read(ref keys));
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = TimeSpan.FromSeconds(8);
        var probes = 0;
        var business = 0;
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (context.Request.Headers.TryGetValue(StandardWebhookConstants.Headers.Challenge, out var challenge)) {
                if (Interlocked.Increment(ref probes) == 1) {
                    var proof = await ProofAsync(previous, challenge.ToString());
                    arrived.TrySetResult();
                    await release.Task.WaitAsync(limit, context.RequestAborted);
                    context.Response.Headers[StandardWebhookConstants.Headers.ChallengeResponse] = proof;
                } else {
                    context.Response.Headers[StandardWebhookConstants.Headers.ChallengeResponse] = await ProofAsync(active, challenge.ToString());
                }
            } else {
                Interlocked.Increment(ref business);
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        using var http = peer.CreateClient();
        await using var host = await StartAsync(http, services => services.AddSingleton(source.Object));
        var endpoint = await EnrollAsync(host, peer.Address);
        var pending = VerifyAsync(host, endpoint);
        try {
            await arrived.Task.WaitAsync(limit);
            Volatile.Write(ref keys, new(Guid.NewGuid(), active, []));
        } finally {
            release.TrySetResult();
            await pending.WaitAsync(limit);
        }

        var stale = await pending;
        Assert.Equal(PushVerificationStatus.Stale, stale.Status);
        Assert.Null(stale.Revision);
        await using (var scope = host.Services.CreateAsyncScope()) {
            var row = await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
            Assert.NotNull(row);
            var state = scope.ServiceProvider.GetRequiredService<PushBindingStateStore>().Read(row);
            Assert.Equal(PushBindingPermission.Pending, state.Permission);
            Assert.Null(state.VerifiedKeyRevision);
        }
        var withheld = await SendAsync(host, endpoint);
        Assert.Equal((TransportStatus.Skipped, "endpoint-verification-pending"), (withheld.Result.Status, withheld.Result.Reason));
        Assert.Equal(0, Volatile.Read(ref business));

        Assert.Equal(PushVerificationStatus.Verified, (await VerifyAsync(host, endpoint)).Status);
        Assert.Equal(TransportStatus.Accepted, (await SendAsync(host, endpoint)).Result.Status);
        Assert.Equal(1, Volatile.Read(ref business));
        Assert.Equal(2, Volatile.Read(ref probes));
    }

    internal static Task<ManagedPushHost> StartAsync(PushHttpHandler http, Action<IServiceCollection>? configure = null) =>
        StartAsync(ManagedPushHost.HttpFactory(http), configure);

    internal static Task<ManagedPushHost> StartAsync(IHttpClientFactory http, Action<IServiceCollection>? configure = null) =>
        ManagedPushHost.StartAsync(schema => schema.UsePush().AddStandardWebhooks().UseSymmetricSigning().UseEndpointVerification(), services => {
            services.AddSingleton(http);
            configure?.Invoke(services);
        });

    internal static Task<PushEndpoint> EnrollAsync(ManagedPushHost host, Uri address) =>
        ManagedPushHost.EnrollAsync(host.Services, StandardWebhookConstants.Provider, WebhookVectors.EndpointId, address.OriginalString,
            credentials: new() { ["whsec"] = WebhookVectors.Secret });

    internal static Task<PushVerificationResult> VerifyAsync(ManagedPushHost host, PushEndpoint endpoint) => VerifyAsync(host.Services, endpoint);

    internal static async Task<PushVerificationResult> VerifyAsync(IServiceProvider services, PushEndpoint endpoint) {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<StandardWebhookVerification>().VerifyAsync(endpoint);
    }

    internal static Task<DeliveryOutcome> SendAsync(ManagedPushHost host, PushEndpoint endpoint) => SendAsync(host.Services, endpoint);

    internal static async Task<DeliveryOutcome> SendAsync(IServiceProvider services, PushEndpoint endpoint) =>
        Assert.Single((await SendReportAsync(services, endpoint)).Outcomes);

    internal static async Task<PushReport> SendReportAsync(IServiceProvider services, PushEndpoint endpoint) {
        await using var scope = services.CreateAsyncScope();
        return Assert.IsType<PushExecuted>(await scope.ServiceProvider.GetRequiredService<IPushService>().SendAsync(new PushNotification(
            "order", PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{}"u8),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)]), PushOptions.Default))).Report;
    }

    internal static async Task<string> ProofAsync(StandardWebhookHmacKey key, string challenge) =>
        "v1," + Convert.ToBase64String((await key.ChallengeMacAsync(challenge)).Span);
}
