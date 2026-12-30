using System;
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
using Schemata.Abstractions.Advisors;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Advisors;
using Schemata.Push.StandardWebhooks.Tests;
using Schemata.Push.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.StandardWebhooks.Integration.Tests;

public sealed partial class StandardWebhookWireShould
{
    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(true, "{}")]
    [InlineData(true, "{\"invoice\":\"in_123\"}")]
    [InlineData(true, "null")]
    [InlineData(false, "{ \"invoice\" : \"in_123\" }\n")]
    public async Task Send_And_Sign_Final_Bytes_From_A_Single_Business_Notification(bool project, string data) {
        var occurredAt = new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero);
        var expected = Encoding.UTF8.GetBytes(project
            ? "{\"type\":\"invoice.paid\",\"timestamp\":\"2024-05-06T07:08:09+00:00\",\"data\":" + data + "}"
            : data);
        byte[]? body = null;
        string? mediaType = null;
        string? signature = null;
        var calls = 0;
        var http = ManagedPushHost.HttpFactory(async (request, token) => {
            Interlocked.Increment(ref calls);
            body = await request.Content!.ReadAsByteArrayAsync(token);
            mediaType = request.Content.Headers.ContentType?.MediaType;
            signature = request.Headers.GetValues("webhook-signature").Single();
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        await using var app = await ManagedPushHost.StartAsync(schema => {
            var webhook = schema.UsePush().AddStandardWebhooks().UseSymmetricSigning();
            if (project) webhook.UseRecommendedJson();
        }, services => {
            services.AddSingleton<TimeProvider>(new FixedWebhookTime(WebhookVectors.When));
            services.AddSingleton(http);
        });
        var delivery = await app.EnrollAsync(StandardWebhookConstants.Provider, WebhookVectors.EndpointId, WebhookVectors.Address.OriginalString,
            credentials: new() { ["whsec"] = WebhookVectors.Secret });
        using var scope = app.Services.CreateScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "msg_invoice", PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, Encoding.UTF8.GetBytes(data)),
            new FixedTarget([new(delivery.Reference, delivery.Version)], "invoice.paid"), PushOptions.Default, OccurredAt: occurredAt)));

        Assert.Equal(TransportStatus.Accepted, Assert.Single(executed.Report.Outcomes).Result.Status);
        Assert.Equal(PushConstants.MediaTypes.Json, mediaType);
        Assert.Equal(expected, body);
        if (project) {
            using var posted = JsonDocument.Parse(body!);
            Assert.Equal("invoice.paid", posted.RootElement.GetProperty("type").GetString());
            Assert.Equal(occurredAt, posted.RootElement.GetProperty("timestamp").GetDateTimeOffset());
            Assert.Equal(data, posted.RootElement.GetProperty("data").GetRawText());
        }
        var secret = Convert.FromBase64String(WebhookVectors.Secret["whsec_".Length..]);
        var input = Encoding.UTF8.GetBytes("msg_invoice.1674087231.").Concat(expected).ToArray();
        Assert.Equal("v1," + Convert.ToBase64String(HMACSHA256.HashData(secret, input)), signature);
        Assert.Equal(1, calls);
    }
}

public sealed partial class StandardWebhookTransportShould
{
    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Apply_Shared_Push_Rejection_Before_A_Webhook_Can_Post() {
        var calls = 0;
        var http = ManagedPushHost.HttpFactory((_, _) => {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        await using var app = await ManagedPushHost.StartAsync(schema => {
            var push = schema.UsePush().AddDeliveryAdvisor<BlockWebhook>();
            push.AddStandardWebhooks().UseSymmetricSigning();
        }, services => services.AddSingleton(http));
        var endpoint = await EnrollAsync(app, WebhookVectors.Address);
        using var scope = app.Services.CreateScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var execution = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "msg_blocked", PushContent.FromBytes(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [42]),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)]), PushOptions.Default)));

        var outcome = Assert.Single(execution.Report.Outcomes);
        Assert.Equal((TransportStatus.Rejected, PushConstants.PolicyDenied), (outcome.Result.Status, outcome.Result.Reason));
        Assert.Null(outcome.Attempt);
        Assert.Null(outcome.StartedAt);
        Assert.Equal(0, calls);
    }

    public sealed class BlockWebhook : IPushDeliveryAdvisor
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, PushDelivery delivery, CancellationToken ct) =>
            Task.FromResult(AdviseResult.Block);
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(null, true, "{}", "invalid-event-type")]
    [InlineData("invoice\npaid", true, "{}", "invalid-event-type")]
    [InlineData("invoice.paid", false, "{}", "missing-event-time")]
    [InlineData("invoice.paid", true, "{", "invalid-event-data")]
    public async Task Reject_Invalid_Recommended_Json_Before_Signing(string? eventType, bool hasTime, string data, string reason) {
        var key = new Mock<IStandardWebhookV1Key>(MockBehavior.Strict);
        var keys = new Mock<IStandardWebhookKeys>(MockBehavior.Strict);
        var calls = 0;
        var http = ManagedPushHost.HttpFactory((_, _) => {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        await using var app = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddStandardWebhooks().UseSymmetricSigning().UseRecommendedJson(), services => {
            services.AddSingleton(keys.Object);
            services.AddSingleton(http);
        });
        var endpoint = await EnrollAsync(app, WebhookVectors.Address);
        keys.Setup(k => k.GetAsync(endpoint, CancellationToken.None)).ReturnsAsync(new StandardWebhookKeySet(Guid.NewGuid(), key.Object, []));
        using var scope = app.Services.CreateScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var execution = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "msg_invoice", PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, Encoding.UTF8.GetBytes(data)),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)], eventType), PushOptions.Default, OccurredAt: hasTime ? WebhookVectors.When : null)));

        var outcome = Assert.Single(execution.Report.Outcomes);
        Assert.Equal((TransportStatus.Rejected, reason), (outcome.Result.Status, outcome.Result.Reason));
        Assert.Null(outcome.Attempt);
        Assert.Null(outcome.StartedAt);
        key.VerifyNoOtherCalls();
        Assert.Equal(0, calls);
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Skip_Expired_Business_Post_After_Waiting_For_An_Http_Slot(bool expires) {
        var heldAtServer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = 0;
        string? timestamp = null;
        string? signature = null;
        await using var server = await WebhookResponseServer.StartAsync(async context => {
            if (HttpMethods.IsGet(context.Request.Method)) {
                heldAtServer.SetResult();
                await release.Task.WaitAsync(context.RequestAborted);
            } else {
                timestamp = context.Request.Headers["webhook-timestamp"].ToString();
                signature = context.Request.Headers["webhook-signature"].ToString();
                Interlocked.Increment(ref posts);
            }

            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });

        using var http = server.CreateClient(TimeSpan.FromSeconds(10));
        var clock = new FixedWebhookTime(WebhookVectors.When);
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var forwarding = new ForwardingHandler(http, prepared);
        await using var app = await OpenAsync(forwarding, clock);
        var endpoint = await EnrollAsync(app, server.Address);
        using var scope = app.Services.CreateScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        using var holderClient = new HttpClient(http, disposeHandler: false);
        using var holder = new HttpRequestMessage(HttpMethod.Get, server.Address);
        var held = holderClient.SendAsync(holder);
        try {
            await heldAtServer.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var sending = push.SendAsync(new PushNotification(
                "msg_waiting", PushContent.FromBytes(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [42]),
                new FixedTarget([new(endpoint.Reference, endpoint.Version)]),
                new PushOptions { TimeToLive = TimeSpan.FromSeconds(10) })).AsTask();
            await prepared.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(sending.IsCompleted);

            if (!expires) {
                await using var mutation = app.Services.CreateAsyncScope();
                var row = await mutation.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
                Assert.NotNull(row);
                await mutation.ServiceProvider.GetRequiredService<IPushSubscriptionManager>().RotateAsync("users/alice",
                    endpoint.Reference, endpoint.Version, row.Timestamp, new(server.Address.OriginalString, new() { ["whsec"] = WebhookVectors.SecretTwo }));
            }
            clock.Advance(TimeSpan.FromSeconds(expires ? 10 : 8));
            release.SetResult();

            var execution = Assert.IsType<PushExecuted>(await sending);
            var outcome = Assert.Single(execution.Report.Outcomes);

            if (expires) {
                Assert.IsType<PushNotSent>(outcome.Result);
                Assert.Equal((TransportStatus.Expired, "ttl_elapsed"), (outcome.Result.Status, outcome.Result.Reason));
                Assert.Null(outcome.Attempt);
                Assert.Null(outcome.StartedAt);
                Assert.Equal(0, Volatile.Read(ref posts));
            } else {
                Assert.Equal(TransportStatus.Accepted, outcome.Result.Status);
                Assert.Equal(1, outcome.Attempt);
                Assert.Equal(1, Volatile.Read(ref posts));
                Assert.Equal("1674087239", timestamp);
                var rotated = Convert.FromBase64String(WebhookVectors.SecretTwo["whsec_".Length..]);
                byte[] signedBytes = [.. "msg_waiting.1674087239."u8, 42];
                Assert.Equal("v1," + Convert.ToBase64String(HMACSHA256.HashData(rotated, signedBytes)), signature);
            }
        } finally {
            release.TrySetResult();
            using var response = await held;
        }
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(200, "declared", TransportStatus.Accepted, null)]
    [InlineData(200, "streamed", TransportStatus.Accepted, null)]
    [InlineData(200, "interrupted", TransportStatus.Accepted, null)]
    [InlineData(410, "streamed", TransportStatus.Revoked, "endpoint-gone")]
    [InlineData(410, "interrupted", TransportStatus.Revoked, "endpoint-gone")]
    [InlineData(429, "interrupted", TransportStatus.TransientFailure, "endpoint-throttled")]
    [InlineData(503, "declared", TransportStatus.TransientFailure, "remote-temporary-failure")]
    [InlineData(0, "interrupted", TransportStatus.Unknown, "transport-failed")]
    public async Task Classify_Observed_Http_Status_Even_Without_A_Bounded_Body(int status, string body, TransportStatus expected, string? reason) {
        var posts = 0;
        await using var server = await WebhookResponseServer.StartAsync(async context => {
            Interlocked.Increment(ref posts);
            if (status == 0) {
                context.Abort();
                return;
            }

            context.Response.StatusCode = status;
            context.Response.Headers.RetryAfter = "00023";
            await WebhookResponseServer.WriteUnavailableBodyAsync(context, body);
        });
        using var http = server.CreateClient();
        await using var app = await OpenAsync(http);
        var endpoint = await EnrollAsync(app, server.Address);
        await using var scope = app.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredKeyedService<IPushTransport>(StandardWebhookConstants.Provider)
            .TrySendAsync(Attempt(endpoint));

        Assert.IsNotType<PushNotSent>(result);
        Assert.Equal((expected, reason), (result.Status, result.Reason));
        Assert.Equal(status is 429 or 503 ? WebhookVectors.When.AddSeconds(23) : (DateTimeOffset?)null, result.RetryAt);
        if (status != 0) Assert.Equal(1, Volatile.Read(ref posts));
        var row = await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
        if (status == 410) Assert.Null(row);
        else Assert.NotNull(row);
    }

    private sealed class ForwardingHandler(HttpMessageHandler inner, TaskCompletionSource prepared) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            prepared.TrySetResult();
            return base.SendAsync(request, ct);
        }
    }
}

