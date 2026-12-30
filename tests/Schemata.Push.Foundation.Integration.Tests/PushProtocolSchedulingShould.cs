using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Push.CloudEvents;
using Schemata.Push.CloudEvents.Http;
using Schemata.Push.CloudEvents.Nats;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Advisors;
using Schemata.Push.StandardWebhooks;
using Schemata.Push.Tests.Fixtures;
using Schemata.Push.CloudEvents.Tests;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushProtocolSchedulingShould
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = PushProtocolSchedulingShould.Now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(30, 60, false)]
    [InlineData(120, 120, false)]
    [InlineData(600, null, false)]
    [InlineData(30, 60, true)]
    [InlineData(120, 120, true)]
    [InlineData(600, null, true)]
    public async Task Deferred_Notification_Retries_Only_The_Eligible_CloudEvent_With_The_Original_Wire_Body(int retryAfter, int? nextDelay, bool queued) {
        var clock = new Clock();
        var deadline = Now.AddMinutes(10);
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        var plans = new List<JobContext>();
        scheduler.Setup(s => s.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((JobContext context, AdviceContext _, CancellationToken _) => {
                plans.Add(context);
                var uid = Guid.NewGuid();
                return new SchemataJobExecution {
                    Uid = uid, Name = uid.ToString("N"), CanonicalName = $"operations/{uid:N}",
                    JobKey = PushDispatchJob.JobKey, State = ExecutionState.Pending, StartTime = context.StartTime ?? Now.UtcDateTime,
                };
            });
        var publications = new List<byte[]>();
        var nats = new Mock<NatsPublisher>(MockBehavior.Strict, TimeProvider.System, (INatsConnectionProvider?)null);
        nats.Setup(p => p.PublishAsync("broker", "orders.paid", It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<PushDelivery>(),
                It.IsAny<Func<CancellationToken, ValueTask<PushNotSent?>>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, string _, ReadOnlyMemory<byte> payload, PushDelivery _, Func<CancellationToken, ValueTask<PushNotSent?>>? admit, CancellationToken ct) => {
                if (admit is not null && await admit(ct) is { } denied) return denied;
                publications.Add(payload.ToArray());
                return null;
            });

        var posts = new ConcurrentQueue<(string Path, byte[] Body)>();
        var retryingPosts = 0;
        await using var peer = await CloudEventHttpPeer.StartAsync(async context => {
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, context.RequestAborted);
            var path = context.Request.Path.ToString();
            posts.Enqueue((path, body.ToArray()));
            var firstFailure = path == "/retrying" && Interlocked.Increment(ref retryingPosts) == 1;
            context.Response.StatusCode = firstFailure ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status202Accepted;
            if (firstFailure) context.Response.Headers["Retry-After"] = retryAfter.ToString(CultureInfo.InvariantCulture);
        });
        var retrying = new Uri(peer.Address, "/retrying");
        var revokedUri = new Uri(peer.Address, "/revoked");
        var acceptedUri = new Uri(peer.Address, queued ? "/accepted" : "/standard");
        using var http = peer.CreateClient([retrying, revokedUri, acceptedUri]);
        var secret = "loopback-test-webhooks-key"u8.ToArray();

        await using var app = await ManagedPushHost.StartAsync(schema => {
            var push = schema.UsePush().UseDeliveryBackoff(new PushBackoff(2, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(2)));
            push.AddCloudEvents().UseHttp().UseNats();
            push.AddStandardWebhooks().UseSymmetricSigning().UseRecommendedJson();
        }, services => {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(ManagedPushHost.HttpFactory(http));
            services.AddSingleton(nats.Object);
            services.AddSingleton(scheduler.Object);
            if (queued) {
                var retry = new Mock<IPushRetryPolicy>(MockBehavior.Strict);
                retry.Setup(policy => policy.GetRetry(It.Is<PushAttempt>(attempt => attempt.Number == 1),
                        It.Is<TransportResult>(result => result.Status == TransportStatus.TransientFailure)))
                    .Returns(new PushRetry(2, Now.AddMinutes(1)));
                services.AddKeyedSingleton(CloudEventsConstants.Provider, retry.Object);
            }
        });
        var a = await app.EnrollAsync(CloudEventsConstants.Provider, "revoked", revokedUri.OriginalString, HttpMetadata());
        var b = await app.EnrollAsync(CloudEventsConstants.Provider, "retrying", retrying.OriginalString, HttpMetadata());
        var c = queued
            ? await app.EnrollAsync(CloudEventsConstants.Provider, "accepted", acceptedUri.OriginalString, HttpMetadata())
            : await app.EnrollAsync(StandardWebhookConstants.Provider, "accepted", acceptedUri.OriginalString,
                credentials: new() { ["whsec"] = "whsec_" + Convert.ToBase64String(secret) });
        var natsEndpoint = await app.EnrollAsync(CloudEventsConstants.Provider, "unconfirmed", "orders.paid", new() {
            [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Nats,
            [CloudEventsConstants.RegistrationConnection] = "broker",
        });
        var json = app.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var content = PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{\"amount\":19}"u8);
        using (var scope = app.Services.CreateScope()) {
            var push = scope.ServiceProvider.GetRequiredService<IPushService>();
            var notification = new PushNotification("payment-17", content,
                new FixedTarget([new(a.Reference, a.Version), new(b.Reference, b.Version), new(c.Reference, c.Version), new(natsEndpoint.Reference, natsEndpoint.Version)], "payment.authorized"), new PushOptions { TimeToLive = deadline - Now },
                "payments/payment-17", "/billing", Now.AddSeconds(-1));
            var accepted = Assert.IsType<PushAccepted>(queued ? await push.EnqueueAsync(notification) : await push.ScheduleAsync(notification, Now.AddSeconds(10)));
            Assert.Equal(queued ? PushMode.Queued : PushMode.Scheduled, accepted.Actual);
        }
        Assert.Empty(posts);
        clock.Now = queued ? Now : Now.AddSeconds(10);

        await using (var scope = app.Services.CreateAsyncScope()) {
            var row = Assert.IsAssignableFrom<SchemataPushSubscription>(
                await scope.ServiceProvider.GetRequiredService<ISubscriptionTargets>().FindAsync(a));
            await scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>()
                .RemoveAsync("users/alice", a.Reference, a.Version, row.Timestamp);
        }
        var initialFire = Assert.Single(plans);
        Assert.Equal(clock.Now.UtcDateTime, initialFire.StartTime);
        var report = await ExecuteAsync(app.Services, initialFire, json);
        Assert.Equal(PushSummary.Unknown, report.Summary);
        Assert.Equal(new[] { a, b, c, natsEndpoint }, report.Outcomes.Select(outcome => outcome.Endpoint));
        var revoked = Assert.Single(report.Outcomes, o => o.Endpoint == a);
        Assert.Equal(TransportStatus.Revoked, revoked.Result.Status);
        Assert.Null(revoked.Attempt);
        Assert.Null(revoked.StartedAt);
        Assert.Null(revoked.Retry);
        Assert.Equal(TransportStatus.Accepted, Assert.Single(report.Outcomes, o => o.Endpoint == c).Result.Status);
        var unknown = Assert.Single(report.Outcomes, o => o.Endpoint == natsEndpoint);
        Assert.Equal(TransportStatus.Unknown, unknown.Result.Status);
        Assert.Equal(1, unknown.Attempt);
        Assert.Null(unknown.Retry);
        Assert.Single(publications);
        var failed = Assert.Single(report.Outcomes, o => o.Endpoint == b);
        Assert.Equal(TransportStatus.TransientFailure, failed.Result.Status);
        Assert.Equal(1, failed.Attempt);
        Assert.Equal(clock.Now.AddSeconds(retryAfter), failed.Result.RetryAt);
        Assert.Single(posts, post => post.Path == acceptedUri.AbsolutePath);
        Assert.Equal(new[] { "/retrying", acceptedUri.AbsolutePath }, posts.Select(post => post.Path));
        if (nextDelay is not { } delay) {
            Assert.Null(failed.Retry);
            Assert.Equal("expires_before_retry", failed.RetryReason);
            Assert.Single(plans);
            return;
        }

        Assert.NotNull(failed.Retry);
        Assert.Equal(2, plans.Count);
        var next = Assert.IsType<RetryDelivery>(JsonSerializer.Deserialize<PushDeliveryPlan>(plans[1].ArgsJson!, json));
        Assert.Equal(b, next.Delivery.Endpoint);
        Assert.Equal(2, next.NextAttempt);
        Assert.Equal(deadline, next.Delivery.ExpiresAt);
        Assert.Equal("payment-17", next.Delivery.NotificationId);
        Assert.Equal("payment.authorized", next.Delivery.Topic);
        Assert.Equal(Now.AddSeconds(-1), next.Delivery.OccurredAt);
        Assert.Equal(content.Bytes.ToArray(), next.Delivery.Content.Bytes.ToArray());
        var due = Assert.IsType<DateTime>(plans[1].StartTime);
        if (queued) Assert.Equal(Now.AddSeconds(delay).UtcDateTime, due);
        else Assert.InRange(due, clock.Now.AddSeconds(delay).UtcDateTime, clock.Now.AddSeconds(120).UtcDateTime);
        clock.Now = new DateTimeOffset(due);
        var retried = Assert.Single((await ExecuteAsync(app.Services, plans[1], json)).Outcomes);
        Assert.Equal(TransportStatus.Accepted, retried.Result.Status);
        Assert.Equal(2, retried.Attempt);
        Assert.Null(retried.Retry);
        Assert.Equal(2, plans.Count);
        Assert.Equal(new[] { "/retrying", acceptedUri.AbsolutePath, "/retrying" }, posts.Select(post => post.Path));
        var sends = posts.Where(post => post.Path == "/retrying").ToArray();
        Assert.Equal(sends[0].Body, sends[1].Body);
        Assert.Single(publications);
    }

    private static Dictionary<string, string?> HttpMetadata() => new() {
        [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Http,
    };

    private static async Task<PushReport> ExecuteAsync(IServiceProvider services, JobContext submitted, JsonSerializerOptions json) {
        using var scope = services.CreateScope();
        var execution = new SchemataJobExecution {
            Uid = Guid.NewGuid(), JobKey = PushDispatchJob.JobKey, State = ExecutionState.Running, Attempt = 1, StartTime = submitted.StartTime ?? Now.UtcDateTime,
        };
        await new PushDispatchJob().ExecuteAsync(new JobContext {
            Method = submitted.Method, Subject = submitted.Subject, ArgsJson = submitted.ArgsJson, StartTime = submitted.StartTime, Execution = execution,
        }, new AdviceContext(scope.ServiceProvider), CancellationToken.None);
        return Assert.IsType<PushReport>(JsonSerializer.Deserialize<PushReport>(execution.Output!, json));
    }
}
