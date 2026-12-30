using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Push.CloudEvents.Http;
using Schemata.Push.CloudEvents.Tests;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.CloudEvents.Integration.Tests;

public sealed class HttpCloudEventsShould
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    private sealed class MutableTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Send_Through_Standalone_Core_And_Http_Host_And_Report_Attempt_Boundaries() {
        var address = new Uri("https://receiver.example.test/orders");

        // 1. Successful 202 acceptance via standalone Core+HTTP host.
        byte[]? capturedBody    = null;
        string? capturedMedia   = null;
        Uri?    capturedUri     = null;
        var calls = 0;
        var httpMock = ManagedPushHost.HttpFactory(async (req, _) => {
            Interlocked.Increment(ref calls);
            capturedUri   = req.RequestUri;
            capturedMedia = req.Content?.Headers.ContentType?.MediaType;
            capturedBody  = req.Content is not null ? await req.Content.ReadAsByteArrayAsync() : null;
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.False(req.Headers.Contains("Authorization"));
            Assert.False(req.Headers.Contains("WebHook-Request-Origin"));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        });

        var okOutcome = await SendThroughHostAsync(address, httpMock);
        Assert.Equal(TransportStatus.Accepted, okOutcome.Result.Status);
        Assert.Equal(1, okOutcome.Attempt);
        Assert.NotNull(okOutcome.StartedAt);
        Assert.Equal("https://receiver.example.test/orders", capturedUri!.AbsoluteUri);
        Assert.Equal("application/cloudevents+json", capturedMedia);
        using var eventBody = JsonDocument.Parse(Assert.IsType<byte[]>(capturedBody));
        Assert.Equal("example.paid", eventBody.RootElement.GetProperty("type").GetString());
        Assert.Equal(1, eventBody.RootElement.GetProperty("data").GetProperty("n").GetInt32());
        Assert.Equal(1, calls);

        // 2. HTTP 307 redirect -> Rejected with exactly one call (no redirect followed).
        var redirectCalls = 0;
        var redirectMock = ManagedPushHost.HttpFactory((_, _) => {
            Interlocked.Increment(ref redirectCalls);
            var resp = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            resp.Headers.Location = new Uri("https://other.example.test/orders");
            return Task.FromResult(resp);
        });
        var redirectOutcome = await SendThroughHostAsync(address, redirectMock);
        Assert.Equal(TransportStatus.Rejected, redirectOutcome.Result.Status);
        Assert.Equal(1, redirectOutcome.Attempt);
        Assert.Equal(1, redirectCalls);

        // 3. A pre-connection policy denial does not consume an attempt.
        var deniedMock = ManagedPushHost.HttpFactory((_, _) =>
            Task.FromException<HttpResponseMessage>(new PushDestinationDeniedException("destination_ip_denied")));
        var deniedOutcome = await SendThroughHostAsync(address, deniedMock);
        Assert.Equal(TransportStatus.Rejected, deniedOutcome.Result.Status);
        Assert.Equal("destination-denied", deniedOutcome.Result.Reason);
        Assert.Null(deniedOutcome.Attempt);
        Assert.Null(deniedOutcome.StartedAt);

        // 4. A disconnect with unclear send progress does not leak the upstream exception.
        var ioMock = ManagedPushHost.HttpFactory((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("reset while reading https://secret.example.test/?token=abc")));
        var ioOutcome = await SendThroughHostAsync(address, ioMock);
        Assert.Equal(TransportStatus.Unknown, ioOutcome.Result.Status);
        Assert.Equal(1, ioOutcome.Attempt);
        Assert.NotNull(ioOutcome.StartedAt);
        Assert.DoesNotContain("secret", ioOutcome.Result.Reason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 5. Caller cancellation propagates instead of becoming a delivery result.
        using var cts = new CancellationTokenSource();
        var cancelMock = ManagedPushHost.HttpFactory((_, token) => {
            cts.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            SendThroughHostAsync(address, cancelMock, cts.Token));
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Project_The_Original_Event_When_A_Deferred_Http_Delivery_Retries(bool queued) {
        var clock = new MutableTime(Now);
        var expiresAt = Now.AddMinutes(10);
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        var fires = new List<JobContext>();
        scheduler.Setup(value => value.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((JobContext fire, AdviceContext _, CancellationToken _) => {
                fires.Add(fire);
                var uid = Guid.NewGuid();
                return new SchemataJobExecution {
                    Uid = uid, Name = uid.ToString("N"), CanonicalName = $"operations/{uid:N}",
                    JobKey = PushDispatchJob.JobKey, State = ExecutionState.Pending, StartTime = fire.StartTime ?? Now.UtcDateTime,
                };
            });

        var posts = new List<(HttpMethod Method, Uri? Address, PushHttpDeadline? Deadline, byte[] Body)>();
        var http = ManagedPushHost.HttpFactory(async (request, ct) => {
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            if (request.Options.TryGetValue(PushHttpHandler.BeforeSend, out var admit)
             && await admit(body, static () => { }, ct) is { } denied) throw new PushHttpAdmissionException(denied);
            var deadline = request.Options.TryGetValue(PushHttpHandler.Deadline, out var d) ? d : (PushHttpDeadline?)null;
            posts.Add((request.Method, request.RequestUri, deadline, body));
            if (posts.Count != 1) return new HttpResponseMessage(HttpStatusCode.Accepted);
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) {
                Headers = { RetryAfter = new(TimeSpan.FromMinutes(2)) },
            };
        });

        await using var host = await ManagedPushHost.StartAsync(schema =>
            schema.UsePush().UseDeliveryBackoff(new(2, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1))).AddCloudEvents().UseHttp(),
            services => {
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton(scheduler.Object);
                services.AddSingleton(http);
            });
        var address = new Uri("https://receiver.example.test/cloud-events");
        var endpoint = await host.EnrollAsync(CloudEventsConstants.Provider, "retrying", address.OriginalString, Metadata());
        var occurred = Now.AddSeconds(-1);
        var initialDue = queued ? Now : Now.AddSeconds(10);
        await using (var scope = host.Services.CreateAsyncScope()) {
            var push = scope.ServiceProvider.GetRequiredService<IPushService>();
            var notification = new PushNotification("payment-17",
                PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{\"amount\":19}"u8),
                new FixedTarget([new(endpoint.Reference, endpoint.Version)], "payment.authorized"),
                new PushOptions { TimeToLive = expiresAt - Now }, "payments/payment-17", "/billing", occurred);
            Assert.IsType<PushAccepted>(queued ? await push.EnqueueAsync(notification) : await push.ScheduleAsync(notification, initialDue));
        }
        Assert.Empty(posts);

        var initial = Assert.Single(fires);
        clock.UtcNow = initialDue;
        await ExecuteAsync(initial);
        Assert.Single(posts);
        Assert.Equal(2, fires.Count);
        clock.UtcNow = initialDue.AddMinutes(2);
        await ExecuteAsync(fires[1]);

        Assert.Equal(2, posts.Count);
        Assert.All(posts, post => {
            Assert.Equal(HttpMethod.Post, post.Method);
            Assert.Equal(address, post.Address);
            var limit = Assert.IsType<PushHttpDeadline>(post.Deadline);
            Assert.Equal(expiresAt, limit.ExpiresAt);
            Assert.Same(clock, limit.Clock);
        });
        using var json = JsonDocument.Parse(posts[1].Body);
        var root = json.RootElement;
        Assert.Equal("payment-17", root.GetProperty("id").GetString());
        Assert.Equal("/billing", root.GetProperty("source").GetString());
        Assert.Equal("payment.authorized", root.GetProperty("type").GetString());
        Assert.Equal("payments/payment-17", root.GetProperty("subject").GetString());
        Assert.Equal(occurred, root.GetProperty("time").GetDateTimeOffset());
        Assert.Equal(19, root.GetProperty("data").GetProperty("amount").GetInt32());

        async Task ExecuteAsync(JobContext fire) {
            await using var scope = host.Services.CreateAsyncScope();
            fire.Execution = new SchemataJobExecution {
                Uid = Guid.NewGuid(), JobKey = PushDispatchJob.JobKey, State = ExecutionState.Running,
                Attempt = 1, StartTime = fire.StartTime ?? Now.UtcDateTime,
            };
            await new PushDispatchJob().ExecuteAsync(fire, new AdviceContext(scope.ServiceProvider), CancellationToken.None);
        }
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(410, TransportStatus.Rejected, null)]
    [InlineData(429, TransportStatus.TransientFailure, 30)]
    [InlineData(502, TransportStatus.Unknown, null)]
    public async Task Map_Plain_Http_Status_Without_Web_Hook_Settlement(int status, TransportStatus expected, int? seconds) {
        var posts = 0;
        await using var peer = await CloudEventHttpPeer.StartAsync(context => {
            Assert.Equal("POST", context.Request.Method);
            Interlocked.Increment(ref posts);
            context.Response.StatusCode = status;
            if (seconds is not null) context.Response.Headers.RetryAfter = "30";
            return Task.CompletedTask;
        });
        using var http = peer.CreateClient([peer.Address]);
        await using var host = await OpenHostAsync(http);
        var endpoint = await EnrollAsync(host, peer.Address);
        for (var attempt = 0; attempt < 2; attempt++) {
            var outcome = await SendAsync(host, endpoint);
            Assert.Equal(expected, outcome.Result.Status);
            Assert.Equal(1, outcome.Attempt);
            Assert.Equal(seconds is { } delay ? Now.AddSeconds(delay) : (DateTimeOffset?)null, outcome.Result.RetryAt);
        }
        Assert.Equal(2, posts);
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(429, "45", "normal", 45)]
    [InlineData(429, "Sat, 19 Dec 2026 10:00:45 GMT", "declared", 45)]
    [InlineData(429, "45", "streamed", 45)]
    [InlineData(503, "Sat, 19 Dec 2026 10:00:45 GMT", "normal", 45)]
    [InlineData(503, "45", "declared", 45)]
    [InlineData(503, "Sat, 19 Dec 2026 10:00:45 GMT", "streamed", 45)]
    [InlineData(503, "not-a-delay", "streamed", -1)]
    [InlineData(429, "9999999999999999999", "declared", -1)]
    public async Task Retain_Retry_After_From_Normal_And_Over_Limit_Responses(int status, string header, string body, int seconds) {
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            context.Response.StatusCode = status;
            context.Response.Headers["Retry-After"] = header;
            if (body == "normal") return;
            if (body == "declared") context.Response.ContentLength = 17;
            await context.Response.StartAsync();
            await context.Response.Body.WriteAsync(new byte[17], context.RequestAborted);
        });
        using var http = peer.CreateClient([peer.Address]);
        var result = await SendThroughHostAsync(peer.Address, http);
        Assert.Equal(1, result.Attempt);
        if (seconds < 0) {
            Assert.Equal(TransportStatus.Rejected, result.Result.Status);
            Assert.Equal($"http.{status}.invalid_retry_after", result.Result.Reason);
        } else {
            Assert.Equal(TransportStatus.TransientFailure, result.Result.Status);
            Assert.Equal(Now.AddSeconds(seconds), result.Result.RetryAt);
        }
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recheck_Expiry_And_Binding_When_The_Http_Slot_Opens(bool rebind) {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var posts = 0;
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            if (context.Request.Method == "GET") {
                entered.TrySetResult();
                await release.Task.WaitAsync(context.RequestAborted);
            } else {
                Interlocked.Increment(ref posts);
            }
            context.Response.StatusCode = 204;
        });
        using var http = peer.CreateClient([peer.Address], new PushHttpOptions {
            MaxConcurrentRequests = 1,
            ConcurrencyAcquireTimeout = TimeSpan.FromSeconds(10),
        });
        var clock = new MutableTime(Now);
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var forwarding = new ForwardingHandler(http, prepared);
        await using var host = await OpenHostAsync(ManagedPushHost.HttpFactory(forwarding), clock);
        var endpoint = await EnrollAsync(host, peer.Address);
        using var holderClient = new HttpClient(http, disposeHandler: false);
        using var holder = new HttpRequestMessage(HttpMethod.Get, peer.Address);
        var held = holderClient.SendAsync(holder);
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var sending = SendAsync(host, endpoint, new PushOptions { TimeToLive = TimeSpan.FromSeconds(10) });
            await prepared.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(sending.IsCompleted);
            if (rebind) {
                await using var scope = host.Services.CreateAsyncScope();
                var row = await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
                Assert.NotNull(row);
                await scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>().RebindAsync("users/alice", endpoint.Reference,
                    endpoint.Version, row.Timestamp, new(new("https://changed.example.test/orders")), Metadata());
            } else {
                clock.UtcNow = Now.AddSeconds(10);
            }
            release.TrySetResult();

            var outcome = await sending;
            Assert.Equal(rebind ? TransportStatus.Revoked : TransportStatus.Expired, outcome.Result.Status);
            Assert.Equal(rebind ? CloudEventsConstants.EndpointUnavailable : PushConstants.TtlElapsed, outcome.Result.Reason);
            Assert.Null(outcome.Attempt);
            Assert.Null(outcome.StartedAt);
            Assert.Equal(0, Volatile.Read(ref posts));
        } finally {
            release.TrySetResult();
            using var response = await held;
        }
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(429, "00045", null, TransportStatus.TransientFailure)]
    [InlineData(503, "Sat, 19 Dec 2026 10:00:45 GMT", null, TransportStatus.TransientFailure)]
    [InlineData(429, "45", "60", TransportStatus.Rejected)]
    public async Task Classify_Interrupted_Http_Responses_From_Observed_Headers(
        int status, string retryAfter, string? duplicate, TransportStatus expected
    ) {
        var address = new Uri("https://receiver.example.test/orders");
        using var response = new HttpResponseMessage((HttpStatusCode)status);
        response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
        if (duplicate is not null) response.Headers.TryAddWithoutValidation("Retry-After", duplicate);
        var http = ManagedPushHost.HttpFactory((_, _) =>
            Task.FromException<HttpResponseMessage>(new PushResponseBodyException(response, PushResponseBodyFailure.Interrupted)));

        var outcome = await SendThroughHostAsync(address, http);

        Assert.Equal(1, outcome.Attempt);
        Assert.Equal(expected, outcome.Result.Status);
        if (expected == TransportStatus.TransientFailure) {
            Assert.Equal($"http.{status}", outcome.Result.Reason);
            Assert.Equal(Now.AddSeconds(45), outcome.Result.RetryAt);
        } else {
            Assert.Equal($"http.{status}.invalid_retry_after", outcome.Result.Reason);
            Assert.Null(outcome.Result.RetryAt);
        }
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData("https://receiver.example.test/orders#changed")]
    [InlineData("https://user@receiver.example.test/orders")]
    public async Task Reject_Invalid_Effective_Uri_At_Enrollment(string changed) {
        var calls = 0;
        var http = ManagedPushHost.HttpFactory((_, _) => {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
        });
        await using var host = await OpenHostAsync(http);
        await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.InvalidArgumentException>(() => EnrollAsync(host, new Uri(changed)));
        Assert.Equal(0, calls);
    }

    private static Task<ManagedPushHost> OpenHostAsync(HttpMessageHandler http, TimeProvider? clock = null) =>
        OpenHostAsync(ManagedPushHost.HttpFactory(http), clock);

    private static Task<ManagedPushHost> OpenHostAsync(IHttpClientFactory http, TimeProvider? clock = null) =>
        ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseHttp(), services => {
            services.AddSingleton<TimeProvider>(clock ?? new MutableTime(Now));
            services.AddSingleton(http);
        });

    private static Dictionary<string, string?> Metadata() => new() {
        [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Http,
    };

    private static Task<PushEndpoint> EnrollAsync(ManagedPushHost host, Uri address, CancellationToken ct = default) =>
        host.EnrollAsync(CloudEventsConstants.Provider, "orders-http", address.OriginalString, Metadata(), ct: ct);

    private static Task<DeliveryOutcome> SendThroughHostAsync(Uri address, HttpMessageHandler http, CancellationToken ct = default) =>
        SendThroughHostAsync(address, ManagedPushHost.HttpFactory(http), ct);

    private static async Task<DeliveryOutcome> SendThroughHostAsync(Uri address, IHttpClientFactory http, CancellationToken ct = default) {
        await using var host = await OpenHostAsync(http);
        var endpoint = await EnrollAsync(host, address, ct);
        return await SendAsync(host, endpoint, ct: ct);
    }

    private sealed class ForwardingHandler(HttpMessageHandler inner, TaskCompletionSource prepared) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            prepared.TrySetResult();
            return base.SendAsync(request, cancellationToken);
        }
    }

    private static async Task<DeliveryOutcome> SendAsync(ManagedPushHost host, PushEndpoint endpoint, PushOptions? options = null,
                                                         CancellationToken ct = default) {
        await using var scope = host.Services.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var content = PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{\"n\":1}"u8);
        var result  = await push.SendAsync(
            new PushNotification(
                "n-http",
                content,
                new FixedTarget([new(endpoint.Reference, endpoint.Version)], "example.paid"),
                options ?? PushOptions.Default,
                Source: "/orders"),
            ct);

        var executed = Assert.IsType<PushExecuted>(result);
        return Assert.Single(executed.Report.Outcomes);
    }
}
