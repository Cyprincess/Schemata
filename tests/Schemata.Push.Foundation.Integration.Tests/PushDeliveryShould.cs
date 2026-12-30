using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Advisors;
using Xunit;
using static Schemata.Push.Foundation.Integration.Tests.Fixtures.PushSchedulingFixture;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushDeliveryShould
{
    [Fact]
    public async Task Deduplicate_Targets_In_First_Seen_Order_Isolate_Connection_Drop_And_Never_Call_Unselected_Transport() {
        var epA = new PushEndpoint("partner", "devices/a", Guid.NewGuid());
        var epB = new PushEndpoint("partner", "devices/b", Guid.NewGuid());
        var epC = new PushEndpoint("partner", "devices/c", Guid.NewGuid());

        var resolver = new Mock<IPushTargetResolver>(MockBehavior.Strict);
        resolver.Setup(r => r.ResolveAsync(It.Is<PushTarget>(t => t is CustomTarget && ((CustomTarget)t).CustomKind == "test-delivery"),
                          It.IsAny<CancellationToken>()))
                .ReturnsAsync([epA, epB, epA, epC]);
        resolver.Setup(r => r.CheckAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((TransportStatus?)null);

        var selected = new Mock<IPushTransport>(MockBehavior.Strict);
        selected.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                .Returns((PushAttempt attempt, CancellationToken _) => attempt.Delivery.Endpoint.Reference switch {
                    "devices/a" => ValueTask.FromResult(new TransportResult(TransportStatus.Accepted, Receipt: "rcpt-a")),
                    "devices/b" => ValueTask.FromException<TransportResult>(new IOException("connection dropped after write")),
                    "devices/c" => ValueTask.FromResult(new TransportResult(TransportStatus.Accepted, Receipt: "rcpt-c")),
                    _           => throw new InvalidOperationException("Unexpected endpoint."),
                });

        var unselected = new Mock<IPushTransport>(MockBehavior.Strict);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataPush();
        services.AddKeyedSingleton("partner", selected.Object);
        services.AddKeyedSingleton("other", unselected.Object);
        services.AddKeyedSingleton(("partner", "test-delivery"), resolver.Object);
        var empty = new Mock<IPushTargetResolver>();
        empty.Setup(r => r.ResolveAsync(It.IsAny<PushTarget>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        services.AddKeyedSingleton(("other", "test-delivery"), empty.Object);
        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var notification = new PushNotification(
            "notif-3dev",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hello"u8),
            new CustomTarget("test-delivery", new Dictionary<string, string?>()),
            PushOptions.Default);

        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(notification));

        Assert.Equal(PushSummary.Unknown, executed.Report.Summary);
        Assert.Collection(executed.Report.Outcomes,
            a => Assert.Equal(("devices/a", TransportStatus.Accepted, 1), (a.Endpoint.Reference, a.Result.Status, a.Attempt)),
            b => Assert.Equal(("devices/b", TransportStatus.Unknown, 1), (b.Endpoint.Reference, b.Result.Status, b.Attempt)),
            c => Assert.Equal(("devices/c", TransportStatus.Accepted, 1), (c.Endpoint.Reference, c.Result.Status, c.Attempt)));
        selected.Verify(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
        unselected.Verify(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Keep_Same_Reference_Across_Distinct_Providers_And_Classify_Unmatched_AllAccepted_PartialFailure_AllFailed() {
        var ver = Guid.NewGuid();
        var p1  = new PushEndpoint("p1", "shared/ref", ver);
        var p2  = new PushEndpoint("p2", "shared/ref", ver);

        var r1 = new Mock<IPushTargetResolver>();
        r1.Setup(r => r.ResolveAsync(It.IsAny<PushTarget>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync((PushTarget t, CancellationToken _) => t is CustomTarget { CustomKind: "empty" } ? Array.Empty<PushEndpoint>() : [p1]);
        r1.Setup(r => r.CheckAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>())).ReturnsAsync((TransportStatus?)null);

        var r2 = new Mock<IPushTargetResolver>();
        r2.Setup(r => r.ResolveAsync(It.IsAny<PushTarget>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync((PushTarget t, CancellationToken _) => t is CustomTarget { CustomKind: "empty" } ? Array.Empty<PushEndpoint>() : [p2]);
        r2.Setup(r => r.CheckAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>())).ReturnsAsync((TransportStatus?)null);

        var t1Status = TransportStatus.Accepted;
        var t2Status = TransportStatus.Accepted;
        var t1 = new Mock<IPushTransport>();
        t1.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync(() => new TransportResult(t1Status));
        var t2 = new Mock<IPushTransport>();
        t2.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync(() => new TransportResult(t2Status));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataPush();
        services.AddKeyedSingleton("p1", t1.Object);
        services.AddKeyedSingleton("p2", t2.Object);
        foreach (var kind in new[] { "empty", "test-delivery" }) {
            services.AddKeyedSingleton(("p1", kind), r1.Object);
            services.AddKeyedSingleton(("p2", kind), r2.Object);
        }
        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var push    = scope.ServiceProvider.GetRequiredService<IPushService>();
        var content = PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "msg"u8);

        var unmatched = Assert.IsType<PushExecuted>(await push.SendAsync(new("u", content, new CustomTarget("empty", new Dictionary<string, string?>()), PushOptions.Default)));
        Assert.Equal(PushSummary.Unmatched, unmatched.Report.Summary);
        Assert.Empty(unmatched.Report.Outcomes);

        var allAccepted = Assert.IsType<PushExecuted>(await push.SendAsync(new("a", content, new CustomTarget("test-delivery", new Dictionary<string, string?>()), PushOptions.Default)));
        Assert.Equal(PushSummary.AllAccepted, allAccepted.Report.Summary);
        Assert.Equal(2, allAccepted.Report.Outcomes.Length);

        t2Status = TransportStatus.Rejected;
        var partial = Assert.IsType<PushExecuted>(await push.SendAsync(new("p", content, new CustomTarget("test-delivery", new Dictionary<string, string?>()), PushOptions.Default)));
        Assert.Equal(PushSummary.PartialFailure, partial.Report.Summary);

        t1Status = TransportStatus.Expired;
        var allFailed = Assert.IsType<PushExecuted>(await push.SendAsync(new("f", content, new CustomTarget("test-delivery", new Dictionary<string, string?>()), PushOptions.Default)));
        Assert.Equal(PushSummary.AllFailed, allFailed.Report.Summary);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Register_One_Implementation_Per_Key_And_Reject_Conflicting_Implementations(bool conflict) {
        var services = new ServiceCollection();
        var calls = new List<PushAttempt>();
        services.AddSingleton(calls);
        services.AddLogging();
        var builder = new Schemata.Push.Foundation.Builders.SchemataPushBuilder(new Schemata.Core.SchemataOptions(), services);
        builder.AddTransport<RecordingTransport>("first").AddTransport<RecordingTransport>("first")
               .AddTransport<RecordingTransport>("second");
        if (conflict) {
            builder.AddTransport<ConflictingTransport>("first");
        }
        var first = new PushEndpoint("first", "pushSubscriptions/first", Guid.NewGuid());
        var second = new PushEndpoint("second", "pushSubscriptions/second", Guid.NewGuid());
        services.AddSchemataPush();
        UseBindings(services, first, second);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var notification = new PushNotification("named", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hello"u8),
            new FixedTarget([new(second.Reference, second.Version), new(first.Reference, first.Version), new(second.Reference, second.Version)]), PushOptions.Default);

        if (conflict) {
            await Assert.ThrowsAsync<InvalidOperationException>(() => push.SendAsync(notification).AsTask());
            Assert.Empty(calls);
            return;
        }

        var result = Assert.IsType<PushExecuted>(await push.SendAsync(notification));
        Assert.Equal(PushSummary.AllAccepted, result.Report.Summary);
        Assert.Collection(calls,
            call => Assert.Equal(second, call.Delivery.Endpoint),
            call => Assert.Equal(first, call.Delivery.Endpoint));
    }

    public sealed class RecordingTransport(List<PushAttempt> calls) : IPushTransport
    {
        public ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct = default) {
            calls.Add(attempt);
            return ValueTask.FromResult(new TransportResult(TransportStatus.Accepted));
        }
    }

    public sealed class ConflictingTransport : IPushTransport
    {
        public ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct = default) =>
            throw new InvalidOperationException("A conflicting registration must not send.");
    }

    [Fact]
    public async Task Reject_Conflicting_Endpoint_Versions_Empty_FixedTarget_And_Mismatched_Provider_Before_First_Send() {
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);

        var mismatchedResolver = new Mock<IPushTargetResolver>(MockBehavior.Strict);
        mismatchedResolver.Setup(r => r.ResolveAsync(It.IsAny<PushTarget>(), It.IsAny<CancellationToken>()))
                          .ReturnsAsync((PushTarget target, CancellationToken _) => target is CustomTarget { CustomKind: "conflicting" }
                              ? [new PushEndpoint("partner", "devices/1", Guid.NewGuid()), new PushEndpoint("partner", "devices/1", Guid.NewGuid())]
                              : [new PushEndpoint("other", "devices/1", Guid.NewGuid())]);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataPush();
        services.AddKeyedSingleton("partner", transport.Object);
        services.AddKeyedSingleton(("partner", "mismatched"), mismatchedResolver.Object);
        services.AddKeyedSingleton(("partner", "conflicting"), mismatchedResolver.Object);
        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var push    = scope.ServiceProvider.GetRequiredService<IPushService>();
        var content = PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "msg"u8);

        await Assert.ThrowsAsync<InvalidArgumentException>(() => push.SendAsync(new PushNotification(
            "conflict-ver",
            content,
            new FixedTarget([
                new("pushSubscriptions/a", Guid.NewGuid()),
                new("pushSubscriptions/a", Guid.NewGuid()),
            ]),
            PushOptions.Default)).AsTask());

        await Assert.ThrowsAsync<InvalidArgumentException>(() => push.SendAsync(new PushNotification(
            "empty-fixed",
            content,
            new FixedTarget([]),
            PushOptions.Default)).AsTask());

        await Assert.ThrowsAsync<InvalidOperationException>(() => push.SendAsync(new PushNotification(
            "bad-resolver",
            content,
            new CustomTarget("mismatched", new Dictionary<string, string?>()),
            PushOptions.Default)).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => push.SendAsync(new PushNotification(
            "bad-resolver-versions", content, new CustomTarget("conflicting", new Dictionary<string, string?>()), PushOptions.Default)).AsTask());

        transport.Verify(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Distinguish_Preflight_Rejection_From_External_Rejection_Across_Json_Round_Trip() {
        var epPreflight = new PushEndpoint("partner", "pushSubscriptions/preflight", Guid.NewGuid());
        var epExternal  = new PushEndpoint("partner", "pushSubscriptions/external", Guid.NewGuid());

        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((PushAttempt attempt, CancellationToken _) => attempt.Delivery.Endpoint.Reference == "pushSubscriptions/preflight"
                     ? new PushNotSent(TransportStatus.Rejected, "policy_denied")
                     : new TransportResult(TransportStatus.Rejected, "upstream_400"));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataPush();
        services.AddKeyedSingleton("partner", transport.Object);
        UseBindings(services, epPreflight, epExternal);
        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "n-reject",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "msg"u8),
            new FixedTarget([new(epPreflight.Reference, epPreflight.Version), new(epExternal.Reference, epExternal.Version)]),
            PushOptions.Default)));

        var json      = JsonSerializer.Serialize<PushResult>(executed, SchemataJson.Default);
        var roundTrip = Assert.IsType<PushExecuted>(JsonSerializer.Deserialize<PushResult>(json, SchemataJson.Default));

        Assert.Collection(roundTrip.Report.Outcomes,
            pre => {
                Assert.Equal(TransportStatus.Rejected, pre.Result.Status);
                Assert.Equal("policy_denied", pre.Result.Reason);
                Assert.Null(pre.Attempt);
                Assert.Null(pre.StartedAt);
            },
            ext => {
                Assert.Equal(TransportStatus.Rejected, ext.Result.Status);
                Assert.Equal("upstream_400", ext.Result.Reason);
                Assert.Equal(1, ext.Attempt);
                Assert.NotNull(ext.StartedAt);
            });
    }

    [Fact]
    public async Task Keep_Second_Endpoint_Deliverable_When_Only_First_Endpoint_Loses_Eligibility() {
        var epA = new PushEndpoint("partner", "pushSubscriptions/a", Guid.NewGuid());
        var epB = new PushEndpoint("partner", "pushSubscriptions/b", Guid.NewGuid());

        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.Is<PushAttempt>(a => a.Delivery.Endpoint == epB), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(new TransportResult(TransportStatus.Accepted, Receipt: "ok-b"));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataPush();
        services.AddKeyedSingleton("partner", transport.Object);
        UseBindings(services, [epA, epB], endpoint => endpoint == epA ? TransportStatus.Revoked : null);
        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "n-elig",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "msg"u8),
            new FixedTarget([new(epA.Reference, epA.Version), new(epB.Reference, epB.Version)]),
            PushOptions.Default)));

        Assert.Equal(PushSummary.PartialFailure, executed.Report.Summary);
        Assert.Collection(executed.Report.Outcomes,
            a => {
                Assert.Equal(TransportStatus.Revoked, a.Result.Status);
                Assert.Null(a.Attempt);
            },
            b => {
                Assert.Equal(TransportStatus.Accepted, b.Result.Status);
                Assert.Equal(1, b.Attempt);
            });
    }

    [Theory]
    [InlineData(60, 120, 180, 60)]
    [InlineData(180, 45, 120, 45)]
    [InlineData(180, 120, 30, 30)]
    public async Task Freeze_Earliest_Deadline_Across_Options_Content_And_Provider_Lifetime(
        int optionSeconds,
        int contentSeconds,
        int providerSeconds,
        int expectedSeconds
    ) {
        var now = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset? observedDeadline = null;
        var ep = new PushEndpoint("partner", "pushSubscriptions/1", Guid.NewGuid());

        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .Callback((PushAttempt attempt, CancellationToken _) => observedDeadline = attempt.Delivery.ExpiresAt)
                 .ReturnsAsync(new TransportResult(TransportStatus.Accepted));

        var contentDeadline = new Mock<IPushContentDeadline>();
        contentDeadline.Setup(d => d.GetExpiresAt(It.IsAny<PushContent>())).Returns(now.AddSeconds(contentSeconds));

        var providerLifetime = new Mock<IPushLifetime>();
        providerLifetime.Setup(l => l.GetExpiry(now, It.IsAny<PushOptions>())).Returns(now.AddSeconds(providerSeconds));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(now));
        services.AddSchemataPush();
        services.AddKeyedSingleton("partner", transport.Object);
        services.AddKeyedSingleton(PushConstants.Content.Text, contentDeadline.Object);
        services.AddKeyedSingleton("partner", providerLifetime.Object);
        UseBindings(services, ep);
        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "n-ttl",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "msg"u8),
            new FixedTarget([new(ep.Reference, ep.Version)]),
            new PushOptions { TimeToLive = TimeSpan.FromSeconds(optionSeconds) })));

        Assert.Equal(PushSummary.AllAccepted, executed.Report.Summary);
        Assert.Equal(now.AddSeconds(expectedSeconds), observedDeadline);
    }

    [Fact]
    public async Task Reject_Zero_Ttl_At_Submission_Without_Calling_Transport_Or_Scheduler() {
        var now       = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        var scheduler = new Mock<Schemata.Scheduling.Skeleton.IScheduler>(MockBehavior.Strict);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(now));
        services.AddSchemataPush();
        services.AddKeyedSingleton("partner", transport.Object);
        services.AddSingleton(scheduler.Object);
        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        await Assert.ThrowsAsync<FailedPreconditionException>(() => push.EnqueueAsync(new PushNotification(
            "n-zero-ttl",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "msg"u8),
            new RecipientTarget("users/1"),
            new PushOptions { TimeToLive = TimeSpan.Zero })).AsTask());

        scheduler.VerifyNoOtherCalls();
        transport.Verify(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("binding", TransportStatus.Expired, "ttl_elapsed")]
    [InlineData("content", TransportStatus.Expired, "ttl_elapsed")]
    [InlineData("filter", TransportStatus.Expired, "ttl_elapsed")]
    [InlineData("block", TransportStatus.Rejected, "policy_denied")]
    [InlineData("handle", TransportStatus.Skipped, "policy_handled")]
    [Trait("Layer", "Integration")]
    public async Task Observe_Final_NotSent_Verdict_Without_Business_IO(string stage, TransportStatus status, string reason) {
        var now = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var endpoint = new PushEndpoint("partner", "devices/1", Guid.NewGuid());
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        var resolver = new Mock<IPushTargetResolver>(MockBehavior.Strict);
        resolver.Setup(r => r.ResolveAsync(It.IsAny<PushTarget>(), It.IsAny<CancellationToken>())).ReturnsAsync([endpoint]);
        resolver.Setup(r => r.CheckAsync(endpoint, It.IsAny<CancellationToken>())).ReturnsAsync(() => {
            if (stage == "binding") clock.Advance(TimeSpan.FromSeconds(1));
            return (TransportStatus?)null;
        });
        var content = new Mock<IPushContentResolver>(MockBehavior.Strict);
        content.Setup(r => r.ResolveAsync(It.IsAny<PushContent>(), endpoint, It.IsAny<CancellationToken>())).ReturnsAsync(() => {
            if (stage == "content") clock.Advance(TimeSpan.FromSeconds(1));
            return PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "resolved"u8);
        });
        var trace = new List<string>();
        var seen = new List<DeliveryOutcome>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddKeyedSingleton("partner", transport.Object);
        services.AddKeyedSingleton(("partner", "test-delivery"), resolver.Object);
        services.AddKeyedSingleton("reference", content.Object);
        services.AddSchemataPush();
        var builder = new Schemata.Push.Foundation.Builders.SchemataPushBuilder(new Schemata.Core.SchemataOptions(), services);
        services.AddSingleton(trace);
        services.AddSingleton(seen);
        services.AddSingleton(new Filter(stage, () => clock.Advance(TimeSpan.FromSeconds(1))));
        builder.AddDeliveryAdvisor<FinalFilter>().AddDeliveryAdvisor<FirstFilter>().AddDeliveryAdvisor<FirstFilter>()
               .AddDeliveryObserver<SaveObservation>().AddDeliveryObserver<FailObservation>().AddDeliveryObserver<SaveObservation>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var result = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification("expired",
            PushContent.FromBytes("reference", "text/plain", [1]), new CustomTarget("test-delivery", new Dictionary<string, string?>()),
            new PushOptions { TimeToLive = TimeSpan.FromSeconds(1) })));

        var outcome = Assert.Single(result.Report.Outcomes);
        Assert.Equal(status, Assert.IsType<PushNotSent>(outcome.Result).Status);
        Assert.Equal(reason, outcome.Result.Reason);
        Assert.Null(outcome.Attempt);
        Assert.Null(outcome.Retry);
        Assert.Equal(outcome, Assert.Single(seen));
        Assert.Equal(["first-filter", "final-filter", "observer-failed", "observed"], trace);
        transport.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("constructor", TransportStatus.Accepted, PushSummary.AllAccepted)]
    [InlineData("order", TransportStatus.Accepted, PushSummary.AllAccepted)]
    [InlineData("callback", TransportStatus.Accepted, PushSummary.AllAccepted)]
    [InlineData("callback", TransportStatus.TransientFailure, PushSummary.AllFailed)]
    [Trait("Layer", "Integration")]
    public async Task Observer_Failures_Do_Not_Change_Transport_Outcomes(string phase, TransportStatus status, PushSummary summary) {
        var trace = new List<string>();
        var seen = new List<DeliveryOutcome>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataPush();
        services.AddSingleton(trace);
        services.AddSingleton(seen);
        services.AddSingleton(new ObserverFailure(phase));
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((PushAttempt attempt, CancellationToken _) => {
                     trace.Add($"send:{attempt.Delivery.Endpoint.Reference}");
                     return new TransportResult(status);
                 });
        services.AddKeyedSingleton("partner", transport.Object);
        new Schemata.Push.Foundation.Builders.SchemataPushBuilder(new Schemata.Core.SchemataOptions(), services)
            .AddDeliveryObserver<SaveObservation>().AddDeliveryObserver<FaultingObserver>().AddDeliveryObserver<SaveObservation>();
        var first = new PushEndpoint("partner", "pushSubscriptions/a", Guid.NewGuid());
        var second = new PushEndpoint("partner", "pushSubscriptions/b", Guid.NewGuid());
        UseBindings(services, first, second);
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();

        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(new("observers",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "message"u8), new FixedTarget([new(first.Reference, first.Version), new(second.Reference, second.Version)]), PushOptions.Default)));

        Assert.Equal(summary, executed.Report.Summary);
        Assert.Collection(executed.Report.Outcomes,
            a => Assert.Equal((first, status), (a.Endpoint, a.Result.Status)),
            b => Assert.Equal((second, status), (b.Endpoint, b.Result.Status)));
        Assert.All(executed.Report.Outcomes, observed => Assert.Equal(1, observed.Attempt));
        string[] expected = phase switch {
            "constructor" => ["activate", "send:pushSubscriptions/a", "send:pushSubscriptions/b"],
            "order" => ["activate", "order", "send:pushSubscriptions/a", "observed", "send:pushSubscriptions/b", "observed"],
            _ => ["activate", "order", "send:pushSubscriptions/a", "callback", "observed", "send:pushSubscriptions/b", "callback", "observed"],
        };
        Assert.Equal(expected, trace);
        if (phase == "constructor") Assert.Empty(seen);
        else Assert.Equal<DeliveryOutcome>(executed.Report.Outcomes, seen);
    }

    public sealed record ObserverFailure(string Phase);

    public sealed class FaultingObserver : IPushDeliveryObserver
    {
        private readonly List<string> _trace;
        private readonly ObserverFailure _failure;

        public FaultingObserver(List<string> trace, ObserverFailure failure) {
            _trace = trace;
            _failure = failure;
            trace.Add("activate");
            if (failure.Phase == "constructor") throw new IOException("Observer activation failed.");
        }

        public int Order {
            get {
                _trace.Add("order");
                return _failure.Phase == "order" ? throw new IOException("Observer order unavailable.") : -1;
            }
        }

        public ValueTask ObserveAsync(DeliveryOutcome outcome, CancellationToken ct = default) {
            _trace.Add("callback");
            throw new IOException("Observation failed.");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Resolved_Content_Deadline_Failure_Is_Local_And_Caller_Cancellation_Stays_Cancellation(bool cancel) {
        var first = new PushEndpoint("partner", "pushSubscriptions/a", Guid.NewGuid());
        var rejected = new PushEndpoint("partner", "pushSubscriptions/b", Guid.NewGuid());
        var last = new PushEndpoint("partner", "pushSubscriptions/c", Guid.NewGuid());
        using var cts = new CancellationTokenSource();
        var clock = new MutableTimeProvider(new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var sent = new List<PushEndpoint>();
        var seen = new List<DeliveryOutcome>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataPush();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(new List<string>());
        services.AddSingleton(seen);
        new Schemata.Push.Foundation.Builders.SchemataPushBuilder(new Schemata.Core.SchemataOptions(), services)
            .AddDeliveryObserver<SaveObservation>();
        var content = new Mock<IPushContentResolver>(MockBehavior.Strict);
        content.Setup(r => r.ResolveAsync(It.IsAny<PushContent>(), It.IsAny<PushEndpoint>(), cts.Token))
               .ReturnsAsync((PushContent _, PushEndpoint endpoint, CancellationToken _) =>
                   PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, System.Text.Encoding.UTF8.GetBytes(endpoint.Reference)));
        services.AddKeyedSingleton("reference", content.Object);
        var deadline = new Mock<IPushContentDeadline>(MockBehavior.Strict);
        deadline.Setup(d => d.GetExpiresAt(It.IsAny<PushContent>())).Returns((PushContent resolved) => {
            if (resolved.Bytes.Span.SequenceEqual("pushSubscriptions/b"u8)) {
                if (cancel) cts.Cancel();
                throw new IOException("Deadline not available.");
            }
            return clock.GetUtcNow().AddMinutes(1);
        });
        services.AddKeyedSingleton(PushConstants.Content.Text, deadline.Object);
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), cts.Token))
                 .ReturnsAsync((PushAttempt attempt, CancellationToken _) => {
                     sent.Add(attempt.Delivery.Endpoint);
                     return new TransportResult(TransportStatus.Accepted);
                 });
        services.AddKeyedSingleton("partner", transport.Object);
        UseBindings(services, first, rejected, last);
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var notification = new PushNotification("deadline-error", PushContent.FromBytes("reference", "text/plain", [1]),
            new FixedTarget([new(first.Reference, first.Version), new(rejected.Reference, rejected.Version), new(last.Reference, last.Version)]), PushOptions.Default);

        if (cancel) {
            var error = await Assert.ThrowsAsync<PushExecutionCanceledException>(() => push.SendAsync(notification, cts.Token).AsTask());
            Assert.Equal(cts.Token, error.CancellationToken);
            var accepted = Assert.Single(error.PartialReport.Outcomes);
            Assert.Equal((first, TransportStatus.Accepted), (accepted.Endpoint, accepted.Result.Status));
            Assert.Equal(accepted, Assert.Single(seen));
            Assert.Equal(first, Assert.Single(sent));
            return;
        }

        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(notification, cts.Token));
        Assert.Equal(PushSummary.PartialFailure, executed.Report.Summary);
        Assert.Equal(new[] { first, last }, sent);
        Assert.Collection(executed.Report.Outcomes,
            a => Assert.Equal((first, TransportStatus.Accepted), (a.Endpoint, a.Result.Status)),
            b => {
                Assert.Equal(rejected, b.Endpoint);
                Assert.Equal("content_unavailable", Assert.IsType<PushNotSent>(b.Result).Reason);
                Assert.Null(b.Attempt);
                Assert.Null(b.StartedAt);
            },
            c => Assert.Equal((last, TransportStatus.Accepted), (c.Endpoint, c.Result.Status)));
        Assert.Equal<DeliveryOutcome>(executed.Report.Outcomes, seen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Check_Expiry_Before_Revalidating_A_Fixed_Binding(bool expired) {
        var clock = new MutableTimeProvider(new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var first = new PushEndpoint("partner", "pushSubscriptions/a", Guid.NewGuid());
        var second = new PushEndpoint("other", "pushSubscriptions/b", Guid.NewGuid());
        var sent = new List<PushEndpoint>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSchemataPush();
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((PushAttempt attempt, CancellationToken _) => {
                     sent.Add(attempt.Delivery.Endpoint);
                     if (expired) clock.Advance(TimeSpan.FromSeconds(1));
                     return new TransportResult(TransportStatus.Accepted);
                 });
        services.AddKeyedSingleton("partner", transport.Object);
        services.AddKeyedSingleton("other", transport.Object);
        var activations = 0;
        UseBindings(services, [first, second], endpoint => {
            if (endpoint == first) return null;
            activations++;
            throw new IOException("Target resolver unavailable.");
        });
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var notification = new PushNotification("resolver", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "message"u8),
            new FixedTarget([new(first.Reference, first.Version), new(second.Reference, second.Version)]), new PushOptions { TimeToLive = TimeSpan.FromSeconds(1) });

        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(notification));

        Assert.Equal(first, Assert.Single(sent));
        Assert.Equal(expired ? 0 : 1, activations);
        Assert.Collection(executed.Report.Outcomes,
            a => Assert.Equal((first, TransportStatus.Accepted), (a.Endpoint, a.Result.Status)),
            b => {
                var notSent = Assert.IsType<PushNotSent>(b.Result);
                Assert.Equal((second, expired ? TransportStatus.Expired : TransportStatus.Rejected), (b.Endpoint, notSent.Status));
                Assert.Equal(expired ? PushConstants.TtlElapsed : "target_check_failed", notSent.Reason);
                Assert.Null(b.Attempt);
                Assert.Null(b.StartedAt);
            });
    }

    public sealed record Filter(string Stage, Action Expire);

    public sealed class FirstFilter(List<string> trace) : IPushDeliveryAdvisor
    {
        public int Order => -1;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, PushDelivery delivery, CancellationToken ct) {
            trace.Add("first-filter");
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    public sealed class FinalFilter(List<string> trace, Filter filter) : IPushDeliveryAdvisor
    {
        public int Order => 1;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, PushDelivery delivery, CancellationToken ct) {
            trace.Add("final-filter");
            if (filter.Stage == "filter") filter.Expire();
            return Task.FromResult(filter.Stage switch {
                "block" => AdviseResult.Block,
                "handle" => AdviseResult.Handle,
                _ => AdviseResult.Continue,
            });
        }
    }

    public sealed class FailObservation(List<string> trace) : IPushDeliveryObserver
    {
        public int Order => -1;
        public ValueTask ObserveAsync(DeliveryOutcome outcome, CancellationToken ct = default) {
            trace.Add("observer-failed");
            throw new IOException("Observer unavailable.");
        }
    }

    public sealed class SaveObservation(List<string> trace, List<DeliveryOutcome> seen) : IPushDeliveryObserver
    {
        public int Order => 1;
        public ValueTask ObserveAsync(DeliveryOutcome outcome, CancellationToken ct = default) {
            trace.Add("observed");
            seen.Add(outcome);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
