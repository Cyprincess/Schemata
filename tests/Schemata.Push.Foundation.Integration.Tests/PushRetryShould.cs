using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;
using static Schemata.Push.Foundation.Integration.Tests.Fixtures.PushSchedulingFixture;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushRetryShould
{
    [Fact]
    public async Task Retry_Only_Confirmed_Transient_Failure_Target_Without_Reexpanding_Audience_And_Preserving_Content_Reference() {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 8, 1, 10, 0, 0, TimeSpan.Zero));
        PushEndpoint? epB = null;

        var attemptsByEndpoint = new List<PushAttempt>();
        var occurredAt = clock.GetUtcNow().AddMinutes(-5);
        var bCallCount = 0;

        var resolverCalls = 0;
        var contentResolver = new Mock<IPushContentResolver>(MockBehavior.Strict);
        contentResolver.Setup(r => r.ResolveAsync(It.Is<PushContent>(c => c.Contract == "ref.v1"), It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
                       .ReturnsAsync((PushContent _, PushEndpoint _, CancellationToken _) => {
                           resolverCalls++;
                           return new PushContent(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "secret-body"u8.ToArray());
                       });

        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((PushAttempt attempt, CancellationToken _) => {
                     attemptsByEndpoint.Add(attempt);
                     if (attempt.Delivery.Endpoint == epB && ++bCallCount == 1) {
                         return new TransportResult(TransportStatus.TransientFailure, "upstream_503", RetryAt: clock.GetUtcNow().AddMinutes(2));
                     }

                     return new TransportResult(TransportStatus.Accepted, Receipt: $"ok-{attempt.Number}");
                 });

        var policy = new Mock<IPushRetryPolicy>(MockBehavior.Strict);
        policy.Setup(p => p.GetRetry(It.IsAny<PushAttempt>(), It.IsAny<TransportResult>()))
              .Returns((PushAttempt _, TransportResult _) => new PushRetry(3, clock.GetUtcNow().AddMinutes(1)));

        var jobKeys = new Mock<IScheduledJobKeyResolver>();
        jobKeys.Setup(keys => keys.ResolveKey(typeof(PushDispatchJob))).Returns("host.push.delivery");
        await using var harness = await SqliteScheduleHarness.CreateAsync(clock, services => {
            services.AddKeyedSingleton("partner", transport.Object);
            services.AddKeyedSingleton("other", transport.Object);
            services.AddScoped(_ => policy.Object);
            services.AddKeyedSingleton("ref.v1", contentResolver.Object);
            services.AddSingleton(jobKeys.Object);
        });

        var epA = await EnrollAsync(harness.Services, "users/1", "partner", "a");
        var second = await EnrollAsync(harness.Services, "users/1", "other", "b");
        epB = second;
        var push = harness.Services.GetRequiredService<IPushService>();
        var accepted = Assert.IsType<PushAccepted>(await push.EnqueueAsync(new PushNotification(
            "notif-retry",
            new PushContent("ref.v1", "application/octet-stream", "ref:v1"u8.ToArray()),
            new RecipientTarget("users/1", "order.ready"),
            new PushOptions { TimeToLive = TimeSpan.FromMinutes(30) },
            "orders/42", "/orders", occurredAt)));
        Assert.Empty(attemptsByEndpoint);

        await harness.Dispatcher.DispatchPendingAsync(CancellationToken.None);

        var jsonOptions = harness.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var ops         = harness.Services.GetRequiredService<IOperationService>();
        var operation   = (await ops.GetAsync(accepted.Operation.CanonicalName!, CancellationToken.None))!;
        var report      = JsonSerializer.Deserialize<PushReport>(operation.Response!.Output!, jsonOptions)!;

        Assert.Equal(PushSummary.PartialFailure, report.Summary);
        Assert.Collection(report.Outcomes,
            item => {
                Assert.Equal(epA, item.Endpoint);
                Assert.Equal(TransportStatus.Accepted, item.Result.Status);
                Assert.Equal(1, item.Attempt);
                Assert.Null(item.Retry);
            },
            item => Assert.Equal(second, item.Endpoint));
        var retryOutcome = Assert.Single(report.Outcomes, item => item.Retry is not null);
        Assert.Equal(second, retryOutcome.Endpoint);
        Assert.Equal(TransportStatus.TransientFailure, retryOutcome.Result.Status);
        Assert.Equal(1, retryOutcome.Attempt);
        Assert.Equal("orders/42", retryOutcome.Retry!.Metadata?.Subject);
        // Protocol RetryAt (+2m) is later than policy NotBefore (+1m).
        Assert.Equal(clock.GetUtcNow().AddMinutes(2).UtcDateTime, retryOutcome.Retry.Metadata?.StartTime);

        // Verify the persisted retry job retains the original content reference, NOT resolved plaintext bytes.
        using (var scope = harness.Services.CreateScope()) {
            var repo = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            var initialRow = await repo.SingleOrDefaultAsync(q => q.Where(x => x.CanonicalName == accepted.Operation.CanonicalName));
            Assert.NotNull(initialRow);
            Assert.Equal("host.push.delivery", initialRow.JobKey);
            var retryRow = await repo.FirstOrDefaultAsync(q => q.Where(x => x.CanonicalName == retryOutcome.Retry.CanonicalName), CancellationToken.None);
            Assert.NotNull(retryRow);
            var retryPlan = Assert.IsType<RetryDelivery>(JsonSerializer.Deserialize<PushDeliveryPlan>(retryRow.ArgsJson!, jsonOptions));
            Assert.Equal("ref.v1", retryPlan.Delivery.Content.Contract);
            Assert.Equal("ref:v1"u8.ToArray(), retryPlan.Delivery.Content.Bytes.ToArray());
        }

        _ = await EnrollAsync(harness.Services, "users/1", "other", "new");
        clock.Advance(TimeSpan.FromMinutes(2));
        await harness.Dispatcher.DispatchPendingAsync(CancellationToken.None);

        using (var scope = harness.Services.CreateScope()) {
            var repo = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            var retryRow = await repo.SingleOrDefaultAsync(q => q.Where(x => x.CanonicalName == retryOutcome.Retry.CanonicalName));
            Assert.NotNull(retryRow);
            Assert.Equal("host.push.delivery", retryRow.JobKey);
            Assert.Equal(1, retryRow.Attempt);
        }
        var nextOperation = (await ops.GetAsync(retryOutcome.Retry.CanonicalName!, CancellationToken.None))!;
        Assert.True(nextOperation.Done);
        var nextReport = JsonSerializer.Deserialize<PushReport>(nextOperation.Response!.Output!, jsonOptions)!;
        var single     = Assert.Single(nextReport.Outcomes);
        Assert.Equal(retryOutcome.DeliveryId, single.DeliveryId);
        Assert.Equal(2, single.Attempt);
        Assert.Equal(TransportStatus.Accepted, single.Result.Status);
        Assert.Equal(3, resolverCalls);
        Assert.Equal(new[] { (epA, 1), (second, 1), (second, 2) },
            attemptsByEndpoint.Select(attempt => (attempt.Delivery.Endpoint, attempt.Number)));
        Assert.All(attemptsByEndpoint, attempt => {
            Assert.Equal("secret-body"u8.ToArray(), attempt.Delivery.Content.Bytes.ToArray());
            Assert.Equal("orders/42", attempt.Delivery.Subject);
            Assert.Equal("order.ready", attempt.Delivery.Topic);
            Assert.Equal("/orders", attempt.Delivery.Source);
            Assert.Equal(occurredAt, attempt.Delivery.OccurredAt);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Require_An_Opt_In_And_Let_A_Keyed_Decline_Override_The_Common_Policy(bool hasCommonPolicy) {
        var now = new DateTimeOffset(2026, 8, 1, 10, 30, 0, TimeSpan.Zero);
        var calls = new List<PushAttempt>();
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((PushAttempt attempt, CancellationToken _) => {
                     calls.Add(attempt);
                     return new TransportResult(attempt.Number == 1 ? TransportStatus.TransientFailure : TransportStatus.Accepted);
                 });
        var common = new Mock<IPushRetryPolicy>(MockBehavior.Strict);
        common.Setup(p => p.GetRetry(It.IsAny<PushAttempt>(), It.IsAny<TransportResult>()))
              .Returns(new PushRetry(2, now.AddMinutes(1)));
        var decline = new Mock<IPushRetryPolicy>(MockBehavior.Strict);
        decline.Setup(p => p.GetRetry(It.IsAny<PushAttempt>(), It.IsAny<TransportResult>())).Returns((PushRetry?)null);

        var clock = new MutableTimeProvider(now);
        await using var harness = await SqliteScheduleHarness.CreateAsync(clock, services => {
            services.AddKeyedSingleton("common", transport.Object);
            services.AddKeyedSingleton("declines", transport.Object);
            if (hasCommonPolicy) services.AddScoped(_ => common.Object);
            services.AddKeyedScoped<IPushRetryPolicy>("declines", (_, _) => decline.Object);
        });
        var a = await EnrollAsync(harness.Services, "users/1", "common", "a");
        var b = await EnrollAsync(harness.Services, "users/1", "declines", "b");
        var accepted = Assert.IsType<PushAccepted>(await harness.Services.GetRequiredService<IPushService>().EnqueueAsync(
            new PushNotification("retry-opt-in", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "message"u8),
                new FixedTarget([new(a.Reference, a.Version), new(b.Reference, b.Version)]), PushOptions.Default)));

        await harness.Dispatcher.DispatchPendingAsync(CancellationToken.None);

        var operations = harness.Services.GetRequiredService<IOperationService>();
        var completed = await operations.GetAsync(accepted.Operation.CanonicalName!);
        var report = Assert.IsType<PushReport>(JsonSerializer.Deserialize<PushReport>(completed.Response!.Output!, SchemataJson.Default));
        Assert.Equal(PushSummary.AllFailed, report.Summary);
        Assert.Collection(report.Outcomes,
            item => {
                Assert.Equal(a, item.Endpoint);
                Assert.Equal(TransportStatus.TransientFailure, item.Result.Status);
                Assert.Equal(hasCommonPolicy, item.Retry is not null);
            },
            item => {
                Assert.Equal(b, item.Endpoint);
                Assert.Equal(TransportStatus.TransientFailure, item.Result.Status);
                Assert.Null(item.Retry);
            });

        clock.Advance(TimeSpan.FromMinutes(1));
        await harness.Dispatcher.DispatchPendingAsync(CancellationToken.None);

        (PushEndpoint, int)[] expected = hasCommonPolicy ? [(a, 1), (b, 1), (a, 2)] : [(a, 1), (b, 1)];
        Assert.Equal(expected, calls.Select(attempt => (attempt.Delivery.Endpoint, attempt.Number)));
    }

    [Theory]
    [InlineData(TransportStatus.Accepted)]
    [InlineData(TransportStatus.Revoked)]
    [InlineData(TransportStatus.Unknown)]
    [InlineData(TransportStatus.Rejected)]
    [InlineData(TransportStatus.Expired)]
    [InlineData(TransportStatus.Skipped)]
    public async Task Never_Retry_Non_Transient_Outcomes_Or_Preflight_Rate_Limiting(TransportStatus status) {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 8, 1, 11, 0, 0, TimeSpan.Zero));
        var ep1   = new PushEndpoint("partner", "pushSubscriptions/status", Guid.NewGuid());
        var ep2   = new PushEndpoint("partner", "pushSubscriptions/ratelimit", Guid.NewGuid());

        var policy    = new Mock<IPushRetryPolicy>(MockBehavior.Strict);
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((PushAttempt attempt, CancellationToken _) => attempt.Delivery.Endpoint.Reference == "pushSubscriptions/ratelimit"
                     ? new PushNotSent(TransportStatus.TransientFailure, "rate_limited", clock.GetUtcNow().AddSeconds(30))
                     : new TransportResult(status, "observed"));

        await using var harness = await SqliteScheduleHarness.CreateAsync(clock, services => {
            services.AddKeyedSingleton("partner", transport.Object);
            services.AddKeyedSingleton("partner", policy.Object);
            UseBindings(services, ep1, ep2);
        });

        var push = harness.Services.GetRequiredService<IPushService>();
        var accepted = Assert.IsType<PushAccepted>(await push.EnqueueAsync(new PushNotification(
            $"notif-{status}",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "msg"u8),
            new FixedTarget([new(ep1.Reference, ep1.Version), new(ep2.Reference, ep2.Version)]),
            PushOptions.Default)));

        await harness.Dispatcher.DispatchPendingAsync(CancellationToken.None);

        var jsonOptions = harness.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var op          = (await harness.Services.GetRequiredService<IOperationService>().GetAsync(accepted.Operation.CanonicalName!, CancellationToken.None))!;
        var report      = JsonSerializer.Deserialize<PushReport>(op.Response!.Output!, jsonOptions)!;

        Assert.All(report.Outcomes, o => Assert.Null(o.Retry));
        var attempted = Assert.Single(report.Outcomes, o => o.Endpoint == ep1);
        Assert.Equal(status, attempted.Result.Status);
        Assert.Equal(1, attempted.Attempt);
        Assert.Equal(status switch {
            TransportStatus.Accepted => PushSummary.PartialFailure,
            TransportStatus.Unknown  => PushSummary.Unknown,
            _                        => PushSummary.AllFailed,
        }, report.Summary);
        var rateLimited = Assert.Single(report.Outcomes, o => o.Endpoint.Reference == "pushSubscriptions/ratelimit");
        Assert.Equal(TransportStatus.TransientFailure, rateLimited.Result.Status);
        Assert.Null(rateLimited.Attempt);
        Assert.Null(rateLimited.StartedAt);
        Assert.NotNull(rateLimited.Result.RetryAt);
        policy.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("budget")]
    [InlineData("exact-deadline")]
    [InlineData("unbounded-retry-after")]
    [InlineData("revoked-before-retry")]
    [InlineData("scheduler-factory-rejected")]
    [InlineData("scheduler-rejected")]
    [InlineData("missing-scheduler")]
    [InlineData("scheduler-lost-reply")]
    public async Task Record_RetryReason_Without_Spreading_When_Retry_Cannot_Be_Scheduled(string scenario) {
        var now = new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);
        var ep  = new PushEndpoint("partner", "devices/1", Guid.NewGuid());
        var checkCalls = 0;

        var targets = new Mock<IPushTargetResolver>();
        targets.Setup(t => t.ResolveAsync(It.IsAny<PushTarget>(), It.IsAny<CancellationToken>())).ReturnsAsync([ep]);
        targets.Setup(r => r.CheckAsync(ep, It.IsAny<CancellationToken>()))
               .ReturnsAsync(() => scenario == "revoked-before-retry" && ++checkCalls >= 2 ? TransportStatus.Revoked : (TransportStatus?)null);

        var transport = new Mock<IPushTransport>();
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(new TransportResult(TransportStatus.TransientFailure, "upstream_503",
                     RetryAt: scenario == "unbounded-retry-after" ? DateTimeOffset.MaxValue : null));

        var policy = new Mock<IPushRetryPolicy>();
        policy.Setup(p => p.GetRetry(It.IsAny<PushAttempt>(), It.IsAny<TransportResult>()))
              .Returns(() => scenario switch {
                  "budget"         => new PushRetry(1, now.AddSeconds(10)),
                  "exact-deadline" => new PushRetry(3, now.AddSeconds(60)), // Exactly equals ExpiresAt!
                  _                => new PushRetry(3, now.AddSeconds(10)),
              });

        var scheduler = new Mock<IScheduler>();
        if (scenario == "scheduler-rejected") {
            scheduler.Setup(s => s.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                     .ThrowsAsync(new InvalidArgumentException());
        } else if (scenario == "scheduler-lost-reply") {
            scheduler.Setup(s => s.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                     .ThrowsAsync(new TimeoutException("reply lost"));
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataJsonSerializer();
        services.AddSingleton<TimeProvider>(new MutableTimeProvider(now));
        services.AddKeyedSingleton("partner", transport.Object);
        services.AddKeyedSingleton(("partner", "test-retry"), targets.Object);
        services.AddKeyedSingleton("partner", policy.Object);
        if (scenario is "scheduler-rejected" or "scheduler-lost-reply" or "unbounded-retry-after") {
            services.AddSingleton(scheduler.Object);
        } else if (scenario == "scheduler-factory-rejected") {
            services.AddScoped<IScheduler>(_ => throw new InvalidOperationException("Scheduler cannot be constructed."));
        }
        services.AddSchemataPush();
        await using var provider = services.BuildServiceProvider();

        PushDeliveryPlan plan = new InitialDelivery(
            new PushNotification("notif-1", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "msg"u8), new CustomTarget("test-retry", new Dictionary<string, string?>()), PushOptions.Default),
            PushMode.Queued, now, scenario == "unbounded-retry-after" ? null : now.AddSeconds(60), [], ["partner"], []);
        var exec = new SchemataJobExecution { Attempt = 1 };
        var ctx  = new JobContext { ArgsJson = JsonSerializer.Serialize(plan, SchemataJson.Default), Execution = exec };

        await new PushDispatchJob().ExecuteAsync(ctx, new AdviceContext(provider), CancellationToken.None);

        var report  = JsonSerializer.Deserialize<PushReport>(exec.Output!, SchemataJson.Default)!;
        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(TransportStatus.TransientFailure, outcome.Result.Status);
        Assert.Equal(1, outcome.Attempt);
        Assert.Null(outcome.Retry);
        var expectedReason = scenario switch {
            "budget"               => "budget_exhausted",
            "exact-deadline"       => "expires_before_retry",
            "unbounded-retry-after" => "retry_time_unavailable",
            "revoked-before-retry" => "target_ineligible",
            "scheduler-factory-rejected" => "retry_rejected",
            "missing-scheduler"           => "scheduler_unavailable",
            _                      => "retry_unknown",
        };
        Assert.Equal(expectedReason, outcome.RetryReason);
        if (scenario == "unbounded-retry-after") scheduler.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, "check")]
    [InlineData(false, "before-result")]
    [InlineData(true, "check")]
    [InlineData(true, "check-error")]
    [InlineData(true, "check-denied")]
    [InlineData(true, "before-result")]
    [InlineData(true, "with-result")]
    public async Task Cancellation_During_Retry_Preserves_First_Or_Later_Transient_Result(bool afterSuccess, string phase) {
        var now = new DateTimeOffset(2026, 8, 1, 12, 30, 0, TimeSpan.Zero);
        var accepted = new PushEndpoint("partner", "devices/a", Guid.NewGuid());
        var failed = new PushEndpoint("partner", "devices/b", Guid.NewGuid());
        using var cancellation = new CancellationTokenSource();
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), cancellation.Token))
                 .ReturnsAsync((PushAttempt a, CancellationToken _) => new TransportResult(a.Delivery.Endpoint == failed
                     ? TransportStatus.TransientFailure : TransportStatus.Accepted));
        var checks = 0;
        var targets = new Mock<IPushTargetResolver>(MockBehavior.Strict);
        targets.Setup(t => t.ResolveAsync(It.IsAny<PushTarget>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(afterSuccess ? [accepted, failed] : [failed, accepted]);
        targets.Setup(t => t.CheckAsync(It.IsAny<PushEndpoint>(), cancellation.Token))
               .ReturnsAsync((PushEndpoint endpoint, CancellationToken ct) => {
                   if (endpoint == failed && ++checks == 2 && phase.StartsWith("check", StringComparison.Ordinal)) {
                       cancellation.Cancel();
                       if (phase == "check-error") throw new System.IO.IOException("Binding unavailable.");
                       if (phase == "check-denied") return TransportStatus.Revoked;
                       ct.ThrowIfCancellationRequested();
                   }
                   return (TransportStatus?)null;
               });
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        if (phase is "before-result" or "with-result") {
            scheduler.Setup(s => s.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), cancellation.Token))
                     .Returns((JobContext _, AdviceContext _, CancellationToken ct) => {
                         cancellation.Cancel();
                         return phase == "with-result"
                             ? Task.FromResult(new SchemataJobExecution { CanonicalName = "operations/accepted", State = ExecutionState.Pending })
                             : Task.FromCanceled<SchemataJobExecution>(ct);
                     });
        }
        var retry = new Mock<IPushRetryPolicy>(MockBehavior.Strict);
        retry.Setup(p => p.GetRetry(It.IsAny<PushAttempt>(), It.IsAny<TransportResult>())).Returns(new PushRetry(2, now.AddMinutes(1)));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataJsonSerializer();
        services.AddSingleton<TimeProvider>(new MutableTimeProvider(now));
        services.AddKeyedSingleton("partner", transport.Object);
        services.AddKeyedSingleton(("partner", "test-retry"), targets.Object);
        services.AddKeyedSingleton("partner", retry.Object);
        services.AddSingleton(scheduler.Object);
        services.AddSchemataPush();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        PushDeliveryPlan plan = new InitialDelivery(new PushNotification("cancel-retry", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hi"u8),
            new CustomTarget("test-retry", new Dictionary<string, string?>()), PushOptions.Default),
            PushMode.Queued, now, now.AddMinutes(5), [], ["partner"], []);
        var job = new JobContext { ArgsJson = JsonSerializer.Serialize(plan, SchemataJson.Default), Execution = new() { Attempt = 1 } };

        var error = await Assert.ThrowsAsync<PushExecutionCanceledException>(() =>
            new PushDispatchJob().ExecuteAsync(job, new AdviceContext(scope.ServiceProvider), cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(afterSuccess ? PushSummary.PartialFailure : PushSummary.AllFailed, error.PartialReport.Summary);
        Assert.Equal(afterSuccess ? new[] { accepted, failed } : [failed], error.PartialReport.Outcomes.Select(o => o.Endpoint));
        if (afterSuccess) Assert.Equal(TransportStatus.Accepted, error.PartialReport.Outcomes[0].Result.Status);
        Assert.Null(job.Execution?.Output);
        var observed = Assert.Single(error.PartialReport.Outcomes, o => o.Endpoint == failed);
        Assert.Equal(1, observed.Attempt);
        Assert.Equal(TransportStatus.TransientFailure, observed.Result.Status);
        Assert.Equal(phase == "before-result" ? "retry_unknown" : null, observed.RetryReason);
        Assert.Equal(phase == "with-result" ? "operations/accepted" : null, observed.Retry?.CanonicalName);
    }


    [Fact]
    public async Task Retry_Write_Then_Lost_Response_Does_Not_Lose_Original_Outcome_Or_Resubmit() {
        var now = new DateTimeOffset(2026, 8, 1, 12, 45, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var endpoint = new PushEndpoint("partner", "pushSubscriptions/b", Guid.NewGuid());
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(new TransportResult(TransportStatus.TransientFailure, "upstream_503"));
        var retry = new Mock<IPushRetryPolicy>(MockBehavior.Strict);
        retry.Setup(p => p.GetRetry(It.IsAny<PushAttempt>(), It.IsAny<TransportResult>())).Returns(new PushRetry(2, now.AddMinutes(1)));
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        var triggers = 0;
        scheduler.Setup(s => s.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                 .Returns(async (JobContext job, AdviceContext context, CancellationToken ct) => {
                     var actual = context.ServiceProvider.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
                     var execution = await actual.TriggerAsync<PushDispatchJob>(job, context, ct);
                     if (++triggers == 2) throw new InvalidOperationException("Reply lost after commit.");
                     return execution;
                 });
        await using var harness = await SqliteScheduleHarness.CreateAsync(clock, services => {
            services.AddKeyedSingleton("partner", transport.Object);
            services.AddKeyedSingleton("partner", retry.Object);
            UseBindings(services, endpoint);
            services.AddSingleton(scheduler.Object);
        });
        using var scope = harness.Services.CreateScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var accepted = Assert.IsType<PushAccepted>(await push.EnqueueAsync(new PushNotification("lost-retry",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hi"u8), new FixedTarget([new(endpoint.Reference, endpoint.Version)]), PushOptions.Default)));

        await harness.Dispatcher.DispatchPendingAsync(CancellationToken.None);
        var operation = await harness.Services.GetRequiredService<IOperationService>()
                                     .GetAsync(accepted.Operation.CanonicalName!, CancellationToken.None);
        Assert.NotNull(operation);
        Assert.True(operation.Done);
        var json = harness.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var report = JsonSerializer.Deserialize<PushReport>(operation.Response!.Output!, json)!;
        var observed = Assert.Single(report.Outcomes);
        Assert.Equal(TransportStatus.TransientFailure, observed.Result.Status);
        Assert.Equal(1, observed.Attempt);
        Assert.Equal("retry_unknown", observed.RetryReason);
        Assert.Null(observed.Retry);

        using var independent = harness.Services.CreateScope();
        var rows = independent.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        Assert.Equal(2, await rows.CountAsync(q => q.Where(row => row.JobKey == PushDispatchJob.JobKey)));
        var pending = await rows.SingleOrDefaultAsync(q => q.Where(row => row.State == ExecutionState.Pending));
        Assert.NotNull(pending);
        Assert.Equal(now.AddMinutes(1).UtcDateTime, pending.StartTime);
        var plan = Assert.IsType<RetryDelivery>(JsonSerializer.Deserialize<PushDeliveryPlan>(pending.ArgsJson!, json));
        Assert.Equal(endpoint, plan.Delivery.Endpoint);
        Assert.Equal(observed.DeliveryId, plan.Delivery.Id);
        Assert.Equal(2, plan.NextAttempt);
        transport.Verify(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Reclaiming_Expired_Running_Push_Execution_Without_Settlement_Fails_Safely_And_With_Settlement_Replays_Only_Settlement() {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 8, 1, 13, 0, 0, TimeSpan.Zero));
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        await using var harness = await SqliteScheduleHarness.CreateAsync(clock, services =>
            services.AddKeyedSingleton("partner", transport.Object));

        var endpoint = await EnrollAsync(harness.Services, "users/1", "partner", "reclaim");
        var jsonOptions = harness.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        PushDeliveryPlan plan = new InitialDelivery(
            new PushNotification("notif-reclaim", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "msg"u8), new RecipientTarget("users/1"), PushOptions.Default),
            PushMode.Queued, clock.GetUtcNow(), null, [], ["partner"], []);
        var argsJson = JsonSerializer.Serialize(plan, jsonOptions);

        // 1. Expired Running execution WITHOUT settlement envelope -> reclaimed with Attempt=2 -> safe unknown error, zero sends.
        string unknownCanonical;
        using (var scope = harness.Services.CreateScope()) {
            var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataJobExecution>>();
            var row = new SchemataJobExecution {
                JobKey          = PushDispatchJob.JobKey,
                Method          = "send",
                ArgsJson        = argsJson,
                State           = ExecutionState.Running,
                Attempt         = 1,
                StartTime       = clock.GetUtcNow().AddMinutes(-5).UtcDateTime,
                LeaseExpireTime = clock.GetUtcNow().AddMinutes(-1).UtcDateTime,
            };
            Assert.Equal(MutationResult.Applied, await mutation.CreateAsync(row));
            unknownCanonical = row.CanonicalName!;
        }

        await harness.Dispatcher.DispatchPendingAsync(CancellationToken.None);

        var ops       = harness.Services.GetRequiredService<IOperationService>();
        var unknownOp = (await ops.GetAsync(unknownCanonical, CancellationToken.None))!;
        Assert.True(unknownOp.Done);
        Assert.Null(unknownOp.Response);
        Assert.NotNull(unknownOp.Error);
        Assert.Equal("Push execution outcome is unknown.", unknownOp.Error.Message);

        // 2. Expired Running execution WITH existing settlement envelope -> replays settlement only, zero job body execution.
        string settledCanonical;
        var priorReportJson = JsonSerializer.Serialize(new PushReport("notif-reclaim", PushSummary.AllAccepted, [
            new DeliveryOutcome("already-sent", endpoint, 1, clock.GetUtcNow().AddMinutes(-3),
                new TransportResult(TransportStatus.Accepted, Receipt: "prior-upstream-receipt")),
        ]), jsonOptions);
        using (var scope = harness.Services.CreateScope()) {
            var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataJobExecution>>();
            var row = new SchemataJobExecution {
                JobKey                  = PushDispatchJob.JobKey,
                Method                  = "send",
                ArgsJson                = argsJson,
                State                   = ExecutionState.Running,
                Attempt                 = 1,
                StartTime               = clock.GetUtcNow().AddMinutes(-5).UtcDateTime,
                LeaseExpireTime         = clock.GetUtcNow().AddMinutes(-1).UtcDateTime,
                Output                  = priorReportJson,
                SettlementState         = ExecutionState.Succeeded,
                SettlementEndTime       = clock.GetUtcNow().AddMinutes(-2).UtcDateTime,
                SettlementJobState      = JobState.Completed,
                SettlementRecentRunTime = clock.GetUtcNow().AddMinutes(-2).UtcDateTime,
            };
            Assert.Equal(MutationResult.Applied, await mutation.CreateAsync(row));
            settledCanonical = row.CanonicalName!;
        }

        await harness.Dispatcher.DispatchPendingAsync(CancellationToken.None);

        var settledOp = (await ops.GetAsync(settledCanonical, CancellationToken.None))!;
        Assert.True(settledOp.Done);
        Assert.Null(settledOp.Error);
        Assert.Equal(priorReportJson, settledOp.Response?.Output);

        transport.Verify(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
