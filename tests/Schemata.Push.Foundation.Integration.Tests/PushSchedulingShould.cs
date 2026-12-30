using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Builders;
using Schemata.Push.Foundation.Features;
using Schemata.Push.Foundation.Handlers;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.StandardWebhooks;
using Schemata.Push.Tests.Fixtures;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;
using static Schemata.Push.Foundation.Integration.Tests.Fixtures.PushSchedulingFixture;

namespace Schemata.Push.Foundation.Integration.Tests;

public sealed class PushSchedulingShould
{
    [Theory]
    [InlineData(PushMode.Immediate)]
    [InlineData(PushMode.Queued)]
    [InlineData(PushMode.Scheduled)]
    [Trait("Layer", "Integration")]
    public async Task Preserve_One_Optional_Recipient_Topic_Until_Delivery(PushMode mode) {
        var now = new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var sent = new List<PushAttempt>();
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .Callback((PushAttempt attempt, CancellationToken _) => sent.Add(attempt))
                 .ReturnsAsync(new TransportResult(TransportStatus.Accepted));

        await using var harness = await SqliteScheduleHarness.CreateAsync(clock, services =>
            services.AddKeyedSingleton("partner", transport.Object));
        var endpoint = await EnrollAsync(harness.Services, "accounts/billing", "partner", "topic");
        await using var scope = harness.Services.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var message = new PushNotification("order-1", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "paid"u8),
            new RecipientTarget("accounts/billing", "orders.paid"), PushOptions.Default, Subject: "orders/1");
        var due = now.AddHours(1);
        var result = mode switch {
            PushMode.Immediate => await push.SendAsync(message),
            PushMode.Queued    => await push.EnqueueAsync(message),
            _                  => await push.ScheduleAsync(message, due),
        };

        if (mode == PushMode.Immediate) {
            Assert.Equal(TransportStatus.Accepted, Assert.Single(Assert.IsType<PushExecuted>(result).Report.Outcomes).Result.Status);
        } else {
            var accepted = Assert.IsType<PushAccepted>(result);
            Assert.Equal(mode, accepted.Actual);
            Assert.Equal((mode == PushMode.Queued ? now : due).UtcDateTime, accepted.Operation.Metadata?.StartTime);
            Assert.Empty(sent);
            if (mode == PushMode.Scheduled) {
                await harness.Dispatcher.DispatchPendingAsync(CancellationToken.None);
                Assert.Empty(sent);
                clock.Set(due);
            }

            await harness.Dispatcher.DispatchPendingAsync(CancellationToken.None);
        }

        var delivery = Assert.Single(sent).Delivery;
        Assert.Equal((endpoint, "orders.paid", "orders/1"), (delivery.Endpoint, delivery.Topic, delivery.Subject));
    }


    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(null)]
    [InlineData("reports/daily")]
    public async Task Scheduled_Send_Persists_Only_Explicit_Subject_And_Uses_AddScheduledJob(string? subject) {
        var now = new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero);
        var due = now.AddDays(1);
        var transport = new Mock<IPushTransport>();
        await using var harness = await SqliteScheduleHarness.CreateAsync(now, services =>
            services.AddKeyedSingleton("partner", transport.Object));

        var push    = harness.Services.GetRequiredService<IPushService>();
        var content = PushContent.FromBytes(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [0, 255, 1]);
        var message = new PushNotification("notif-subj", content, new TopicTarget("tenants/acme"), PushOptions.Default, subject);

        var result   = await push.ScheduleAsync(message, due, CancellationToken.None);
        var accepted = Assert.IsType<PushAccepted>(result);
        Assert.Equal("notif-subj", accepted.NotificationId);
        Assert.Equal(PushMode.Scheduled, accepted.Requested);
        Assert.Equal(PushMode.Scheduled, accepted.Actual);
        Assert.Equal(subject, accepted.Operation.Metadata?.Subject);
        Assert.Equal(due.UtcDateTime, accepted.Operation.Metadata?.StartTime);

        using var scope = harness.Services.CreateScope();
        var rows = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var row  = await rows.FirstOrDefaultAsync(q => q.Where(v => v.CanonicalName == accepted.Operation.CanonicalName), CancellationToken.None);
        Assert.NotNull(row);
        Assert.Null(row.Job);
        Assert.Equal(PushDispatchJob.JobKey, row.JobKey);
        Assert.Equal(subject, row.Subject);
        Assert.NotEqual(Guid.Empty, row.Uid);
        Assert.Equal(subject, OperationMapper.FromExecution(row).Metadata?.Subject);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Persist_Host_Time_And_Json_And_Resolve_The_Current_Audience_On_Execution(bool scheduled) {
        var submitted = new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(submitted);
        var epA   = new PushEndpoint("partner", "devices/a", Guid.NewGuid());
        var epB   = new PushEndpoint("partner", "devices/b", Guid.NewGuid());
        var epC   = new PushEndpoint("partner", "devices/c", Guid.NewGuid());
        var live  = new List<PushEndpoint> { epA, epB };
        var sent  = new List<PushEndpoint>();

        CustomTarget? resolvedTarget = null;
        var targets = new Mock<IPushTargetResolver>();
        targets.Setup(r => r.ResolveAsync(It.IsAny<PushTarget>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync((PushTarget target, CancellationToken _) => {
                   resolvedTarget = Assert.IsType<CustomTarget>(target);
                   return live.ToArray();
               });
        targets.Setup(r => r.CheckAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync((TransportStatus?)null);

        var transport = new Mock<IPushTransport>();
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync((PushAttempt attempt, CancellationToken _) => {
                     sent.Add(attempt.Delivery.Endpoint);
                     return new TransportResult(TransportStatus.Accepted, Receipt: $"r-{attempt.Delivery.Endpoint.Reference}");
                 });

        await using var harness = await SqliteScheduleHarness.CreateAsync(clock, services => {
            services.Configure<JsonSerializerOptions>(opt => opt.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper);
            services.AddKeyedSingleton("partner", transport.Object);
            services.AddKeyedSingleton(("partner", "merchant"), targets.Object);
        });

        var push    = harness.Services.GetRequiredService<IPushService>();
        var content = PushContent.FromBytes(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [10, 20, 30]);
        var notification = new PushNotification("notif-mut", content, new CustomTarget("merchant", new Dictionary<string, string?> {
            ["merchantId"] = "a", ["merchant_id"] = "b", ["none"] = null, ["empty"] = "",
        }), PushOptions.Default);
        var due = scheduled ? submitted.AddHours(1) : submitted;
        var accepted = Assert.IsType<PushAccepted>(scheduled
            ? await push.ScheduleAsync(notification, due)
            : await push.EnqueueAsync(notification));
        Assert.Equal(due.UtcDateTime, accepted.Operation.Metadata?.StartTime);
        await using (var scope = harness.Services.CreateAsyncScope()) {
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            var row = await repository.SingleOrDefaultAsync(q => q.Where(job => job.CanonicalName == accepted.Operation.CanonicalName));
            Assert.NotNull(row?.ArgsJson);
            using var arguments = JsonDocument.Parse(row.ArgsJson);
            Assert.Equal(submitted, arguments.RootElement.GetProperty("SUBMITTED_AT").GetDateTimeOffset());
        }

        // Mutate logical audience before the first job executes: remove A, add C.
        live.Remove(epA);
        live.Add(epC);

        if (scheduled) {
            await harness.Dispatcher.DispatchPendingAsync(CancellationToken.None);
            Assert.Empty(sent);
            clock.Set(due);
        }
        await harness.Dispatcher.DispatchPendingAsync(CancellationToken.None);

        Assert.Equal([epB, epC], sent);
        Assert.NotNull(resolvedTarget);
        Assert.Equal("merchant", resolvedTarget.CustomKind);
        Assert.Equal(4, resolvedTarget.Params.Count);
        Assert.Equal("a", resolvedTarget.Params["merchantId"]);
        Assert.Equal("b", resolvedTarget.Params["merchant_id"]);
        Assert.Null(resolvedTarget.Params["none"]);
        Assert.Equal("", resolvedTarget.Params["empty"]);
        var op = await harness.Services.GetRequiredService<IOperationService>()
                              .GetAsync(accepted.Operation.CanonicalName!, CancellationToken.None);
        Assert.NotNull(op);
        Assert.True(op.Done);
        var hostJson = harness.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<JsonSerializerOptions>>().Value;
        using var output = JsonDocument.Parse(op.Response!.Output!);
        Assert.Equal("notif-mut", output.RootElement.GetProperty("NOTIFICATION_ID").GetString());
        var report = JsonSerializer.Deserialize<PushReport>(op.Response.Output!, hostJson)!;
        Assert.Equal(PushSummary.AllAccepted, report.Summary);
        Assert.Equal(["devices/b", "devices/c"], report.Outcomes.Select(o => o.Endpoint.Reference));
    }

    [Theory]
    [InlineData(PushMode.Queued, TransportStatus.Accepted)]
    [InlineData(PushMode.Scheduled, TransportStatus.Accepted)]
    [InlineData(PushMode.Queued, TransportStatus.TransientFailure)]
    [InlineData(PushMode.Scheduled, TransportStatus.TransientFailure)]
    [Trait("Layer", "Integration")]
    public async Task Missing_Scheduler_Dispatches_Once_Immediately_With_One_Warning(PushMode mode, TransportStatus status) {
        var now = new DateTimeOffset(2026, 7, 1, 10, 0, 0, TimeSpan.Zero);
        var ep  = new PushEndpoint("observed", "pushSubscriptions/1", Guid.NewGuid());
        var transport = new Mock<IPushTransport>();
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(new TransportResult(status));
        var policy = new Mock<IPushRetryPolicy>(MockBehavior.Strict);
        policy.Setup(p => p.GetRetry(It.IsAny<PushAttempt>(), It.IsAny<TransportResult>()))
              .Returns(new PushRetry(2, now.AddMinutes(1)));

        var logger = new WarningRecorder();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new MutableTimeProvider(now));
        services.AddKeyedSingleton("observed", transport.Object);
        UseBindings(services, ep);
        services.AddSingleton<ILogger<SendPushHandler>>(logger);
        services.AddSingleton(policy.Object);
        services.AddSchemataPush();
        await using var provider = services.BuildServiceProvider();
        var push    = provider.GetRequiredService<IPushService>();
        var content = PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "message"u8);
        var notification = new PushNotification("n-fallback", content, new FixedTarget([new(ep.Reference, ep.Version)]), PushOptions.Default);

        var result = mode == PushMode.Queued
            ? await push.EnqueueAsync(notification)
            : await push.ScheduleAsync(notification, now.AddDays(1));

        var executed = Assert.IsType<PushExecuted>(result);
        Assert.Equal(mode, executed.Requested);
        Assert.Equal(PushMode.Immediate, executed.Actual);
        Assert.Equal("scheduler_unavailable", executed.FallbackReason);
        var outcome = Assert.Single(executed.Report.Outcomes);
        Assert.Equal(status, outcome.Result.Status);
        Assert.Equal(1, outcome.Attempt);
        Assert.Null(outcome.Retry);
        Assert.Null(outcome.RetryReason);
        policy.VerifyNoOtherCalls();
        transport.Verify(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal([PushConstants.SchedulerUnavailable], logger.WarningIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queued_Submission_And_Built_In_Backoff_Use_Default_Time_Or_The_Host_Override(bool hostClock) {
        var customTime = new DateTimeOffset(2026, 5, 1, 11, 0, 0, TimeSpan.Zero);
        var interval = TimeSpan.FromMinutes(2);
        var endpoint = new PushEndpoint("partner", "pushSubscriptions/clock", Guid.NewGuid());
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        transport.Setup(value => value.TrySendAsync(It.Is<PushAttempt>(attempt => attempt.Delivery.Endpoint == endpoint && attempt.Number == 1), default))
                 .ReturnsAsync(new TransportResult(TransportStatus.TransientFailure));
        var services = new ServiceCollection();
        services.AddLogging();
        if (hostClock) services.AddSingleton<TimeProvider>(new MutableTimeProvider(customTime));
        services.AddSchemataJsonSerializer(_ => { });
        services.AddSchemataPush();
        var options = new SchemataOptions();
        new SchemataPushBuilder(options, services).UseDeliveryBackoff(new(2, interval, interval));
        new DeliveryBackoffFeature().ConfigureServices(services, options, new(), new ConfigurationBuilder().Build(), null!);
        services.AddKeyedSingleton("partner", transport.Object);
        UseBindings(services, endpoint);
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        var submissions = new List<JobContext>();
        scheduler.Setup(value => value.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), default))
                 .ReturnsAsync((JobContext job, AdviceContext _, CancellationToken _) => {
                     submissions.Add(job);
                     return new SchemataJobExecution { CanonicalName = $"operations/clock-{submissions.Count}", StartTime = job.StartTime!.Value };
                 });
        services.AddSingleton(scheduler.Object);
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();

        var before = DateTimeOffset.UtcNow.UtcDateTime;
        var result = Assert.IsType<PushAccepted>(await scope.ServiceProvider.GetRequiredService<IPushService>().EnqueueAsync(
            new PushNotification("clock", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "message"u8),
                new FixedTarget([new(endpoint.Reference, endpoint.Version)]), PushOptions.Default)));
        var after = DateTimeOffset.UtcNow.UtcDateTime;

        var due = Assert.IsType<DateTime>(result.Operation.Metadata?.StartTime);
        var submission = Assert.Single(submissions);
        var json = Schemata.Common.SchemataJson.Default;
        var plan = Assert.IsType<InitialDelivery>(JsonSerializer.Deserialize<PushDeliveryPlan>(submission.ArgsJson!, json));
        if (hostClock) {
            Assert.Equal(customTime.UtcDateTime, due);
            Assert.Equal(customTime, plan.SubmittedAt);
        } else {
            Assert.InRange(plan.SubmittedAt.UtcDateTime, before, due);
            Assert.InRange(due, before, after);
        }

        await using var worker = root.CreateAsyncScope();
        var execution = new SchemataJobExecution { State = ExecutionState.Running, Attempt = 1 };
        submission.Execution = execution;
        var retryBefore = hostClock ? customTime : DateTimeOffset.UtcNow;
        await new PushDispatchJob().ExecuteAsync(submission, new AdviceContext(worker.ServiceProvider), default);
        var retryAfter = hostClock ? customTime : DateTimeOffset.UtcNow;

        var report = Assert.IsType<PushReport>(JsonSerializer.Deserialize<PushReport>(Assert.IsType<string>(execution.Output), json));
        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(TransportStatus.TransientFailure, outcome.Result.Status);
        Assert.Null(outcome.RetryReason);
        Assert.Equal("operations/clock-2", outcome.Retry?.CanonicalName);
        Assert.Equal(2, submissions.Count);
        var scheduled = submissions[1];
        var retryAt = Assert.IsType<DateTime>(scheduled.StartTime);
        Assert.Equal(retryAt, outcome.Retry?.Metadata?.StartTime);
        Assert.InRange(retryAt, (retryBefore + interval / 2).UtcDateTime, (retryAfter + interval).UtcDateTime);
        var retry = Assert.IsType<RetryDelivery>(JsonSerializer.Deserialize<PushDeliveryPlan>(Assert.IsType<string>(scheduled.ArgsJson), json));
        Assert.Equal((endpoint, 2, 2), (retry.Delivery.Endpoint, retry.NextAttempt, retry.MaxAttempts));
        transport.Verify(value => value.TrySendAsync(It.IsAny<PushAttempt>(), default), Times.Once);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Do_Not_Fallback_Or_Resubmit_After_Ambiguous_Verification_Acceptance() {
        var httpCalls = 0;
        var http = ManagedPushHost.HttpFactory((_, _) => {
            Interlocked.Increment(ref httpCalls);
            return Task.FromException<System.Net.Http.HttpResponseMessage>(new InvalidOperationException());
        });
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        var fault = new TimeoutException("acceptance unknown");
        var now = DateTimeOffset.FromUnixTimeSeconds(1674087231);
        await using var host = await ManagedPushHost.StartAsync(schema =>
            schema.UsePush().AddStandardWebhooks().UseSymmetricSigning().UseEndpointVerification(), services => {
                services.AddSingleton<TimeProvider>(new MutableTimeProvider(now));
                services.AddSingleton(http);
                services.AddSingleton(scheduler.Object);
            });
        var endpoint = await host.EnrollAsync(StandardWebhookConstants.Provider, "ep_2fVZdC8Kx9TR4ZoCqHWt3NnLgRb",
            "https://partner.example.test/hooks", credentials: new() { ["whsec"] = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw" });
        await using var scope = host.Services.CreateAsyncScope();
        var api = scope.ServiceProvider.GetRequiredService<PushVerificationScheduler>();
        var parent = new AdviceContext(scope.ServiceProvider);
        var due = now.AddHours(3);
        var revision = Guid.NewGuid();
        const int failedChecks = 1;
        JobContext? submitted = null;
        scheduler.Setup(value => value.TriggerAsync<VerifyPushSubscriptionJob>(It.IsAny<JobContext>(), parent, CancellationToken.None))
                 .Callback((JobContext job, AdviceContext _, CancellationToken _) => submitted = job)
                 .ThrowsAsync(fault);

        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            api.ScheduleAsync(endpoint, revision, failedChecks, due, parent));

        Assert.Same(fault, error);
        Assert.NotNull(submitted);
        Assert.Equal(due.UtcDateTime, submitted.StartTime);
        Assert.Equal(new PushVerificationArgs(endpoint, "users/alice", revision, failedChecks),
            JsonSerializer.Deserialize<PushVerificationArgs>(Assert.IsType<string>(submitted.ArgsJson), Schemata.Common.SchemataJson.Default));
        scheduler.Verify(value => value.TriggerAsync<VerifyPushSubscriptionJob>(submitted, parent, CancellationToken.None), Times.Once);
        scheduler.VerifyNoOtherCalls();
        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task Immediate_Mode_Never_Resolves_Scheduler() {
        var ep = new PushEndpoint("observed", "pushSubscriptions/1", Guid.NewGuid());
        var transport = new Mock<IPushTransport>();
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(new TransportResult(TransportStatus.Accepted));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKeyedSingleton("observed", transport.Object);
        UseBindings(services, ep);
        services.AddScoped<IScheduler>(_ => throw new InvalidOperationException("scheduler factory must not run"));
        services.AddSchemataPush();
        await using var provider = services.BuildServiceProvider();
        var push = provider.GetRequiredService<IPushService>();

        var executed = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "n-imm",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "msg"u8),
            new FixedTarget([new(ep.Reference, ep.Version)]),
            PushOptions.Default)));

        Assert.Equal(PushMode.Immediate, executed.Requested);
        Assert.Equal(PushMode.Immediate, executed.Actual);
        Assert.Null(executed.FallbackReason);
        Assert.Equal(PushSummary.AllAccepted, executed.Report.Summary);
    }

    [Theory]
    [InlineData("max-attempts-gt-1", 0)]
    [InlineData("factory-throws", 0)]
    [InlineData("submit-throws", 1)]
    [InlineData("unregistered-job", 1)]
    [InlineData("lost-reply", 1)]
    [InlineData("cancelled", 1)]
    [Trait("Layer", "Integration")]
    public async Task Installed_Scheduler_Failures_Never_Fall_Back_To_Immediate_Send(string scenario, int expectedSubmissions) {
        using var cts = new CancellationTokenSource();
        var ep        = new PushEndpoint("observed", "pushSubscriptions/1", Guid.NewGuid());
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        var logger = new WarningRecorder();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataJsonSerializer();
        services.AddKeyedSingleton("observed", transport.Object);
        UseBindings(services, ep);
        services.AddSingleton<ILogger<SendPushHandler>>(logger);
        services.AddSchemataPush();

        var failure = scenario switch {
            "factory-throws"    => new InvalidOperationException("Scheduler construction failed."),
            "submit-throws"     => new InvalidOperationException("Scheduler rejected submission."),
            "unregistered-job"  => new InvalidOperationException("Scheduled job type is not registered."),
            "lost-reply"        => new TimeoutException("Reply lost after persistence."),
            _                   => (Exception?)null,
        };
        var submissionCount = 0;
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        scheduler.Setup(s => s.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), cts.Token))
                 .Returns(() => {
                     ++submissionCount;
                     if (scenario == "cancelled") {
                         cts.Cancel();
                         return Task.FromCanceled<SchemataJobExecution>(cts.Token);
                     }

                     return Task.FromException<SchemataJobExecution>(
                         failure ?? new InvalidOperationException("Unexpected submission."));
                 });

        if (scenario == "factory-throws") {
            services.AddScoped<IScheduler>(_ => throw failure!);
        } else {
            services.AddSingleton(scheduler.Object);
        }
        if (scenario == "max-attempts-gt-1") {
            services.Configure<SchemataSchedulingOptions>(opt =>
                Assert.Single(opt.Jobs, registration => registration.JobType == typeof(PushDispatchJob)).MaxAttempts = 3);
        }

        await using var provider = services.BuildServiceProvider();
        var push = provider.GetRequiredService<IPushService>();
        var notification = new PushNotification(
            "n-no-fallback",
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "msg"u8),
            new FixedTarget([new(ep.Reference, ep.Version)]),
            PushOptions.Default);

        var enqueue = () => push.EnqueueAsync(notification, cts.Token).AsTask();
        switch (scenario) {
            case "max-attempts-gt-1":
                var invalid = await Assert.ThrowsAsync<InvalidOperationException>(enqueue);
                Assert.Contains("MaxAttempts", invalid.Message, StringComparison.Ordinal);
                break;
            case "cancelled":
                var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(enqueue);
                Assert.Equal(cts.Token, cancelled.CancellationToken);
                break;
            case "lost-reply":
                var timeout = await Assert.ThrowsAsync<TimeoutException>(enqueue);
                Assert.Same(failure, timeout);
                break;
            default:
                var rejected = await Assert.ThrowsAsync<InvalidOperationException>(enqueue);
                Assert.Same(failure, rejected);
                break;
        }

        Assert.Equal(expectedSubmissions, submissionCount);
        Assert.Empty(transport.Invocations);
        Assert.Empty(logger.WarningIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Preserve_One_Scheduled_Row_When_Submission_Response_Is_Lost_Or_Canceled(bool canceled) {
        var now = new DateTimeOffset(2026, 7, 1, 10, 30, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var endpoint = new PushEndpoint("partner", "pushSubscriptions/durable", Guid.NewGuid());
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        var recorder = new WarningRecorder();
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        using var cancel = new CancellationTokenSource();
        scheduler.Setup(s => s.TriggerAsync<PushDispatchJob>(It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), cancel.Token))
                 .Returns(async (JobContext job, AdviceContext context, CancellationToken ct) => {
                     var real = context.ServiceProvider.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
                     _ = await real.TriggerAsync<PushDispatchJob>(job, context, ct);
                     if (canceled) {
                         cancel.Cancel();
                         ct.ThrowIfCancellationRequested();
                     }
                     throw new TimeoutException("Reply lost after scheduling commit.");
                 });
        await using var harness = await SqliteScheduleHarness.CreateAsync(clock, services => {
            services.AddKeyedSingleton("partner", transport.Object);
            UseBindings(services, endpoint);
            services.AddSingleton(scheduler.Object);
            services.AddSingleton<ILogger<SendPushHandler>>(recorder);
        });
        using var scope = harness.Services.CreateScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var notification = new PushNotification("durable", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "hi"u8),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)]), PushOptions.Default);
        var due = now.AddHours(1);
        var submit = () => push.ScheduleAsync(notification, due, cancel.Token).AsTask();
        if (canceled) {
            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(submit);
            Assert.Equal(cancel.Token, failure.CancellationToken);
        } else {
            await Assert.ThrowsAsync<TimeoutException>(submit);
        }

        using var independent = harness.Services.CreateScope();
        var executions = independent.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var persisted = await executions.SingleOrDefaultAsync(q => q.Where(row => row.JobKey == PushDispatchJob.JobKey));
        Assert.NotNull(persisted);
        Assert.Equal(ExecutionState.Pending, persisted.State);
        Assert.Equal(due.UtcDateTime, persisted.StartTime);
        Assert.Empty(recorder.WarningIds);
        transport.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Remote_Enqueue_Retains_One_Pending_Execution_When_Acceptance_Reply_Is_Lost() {
        var now = new DateTimeOffset(2026, 7, 1, 11, 0, 0, TimeSpan.Zero);
        var clock = new ControllableTime(now);
        using var broker = new BrokerPair(serviceName: "push-lost-reply");
        var transport = new Mock<IPushTransport>(MockBehavior.Strict);
        PushAttempt? sent = null;
        transport.Setup(value => value.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PushAttempt attempt, CancellationToken _) => {
                sent = attempt;
                return new TransportResult(TransportStatus.Accepted);
            });
        var warnings = new WarningRecorder();

        void ObserveDelivery(IServiceCollection services) {
            services.AddKeyedSingleton("partner", transport.Object);
            services.AddSingleton<ILogger<SendPushHandler>>(warnings);
        }

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSchemataPush();
        ObserveDelivery(services);
        broker.ConfigureClient(services, options => options.RequestTimeoutMs = 2_000);

        await using var caller = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var worker = await SqliteScheduleHarness.CreateAsync(clock, workerServices => {
            ObserveDelivery(workerServices);
            broker.ConfigureWorker(workerServices);
        });
        var receiver = await EnrollAsync(worker.Services, "merchants/acme", "partner", "lost-reply-receiver");
        await broker.RunWorkerAsync(worker.Services, BrokerPair.Timeout, CancellationToken.None, async ct => {
            await using var scope = caller.CreateAsyncScope();
            var push = scope.ServiceProvider.GetRequiredService<IPushService>();
            var notification = new PushNotification("n-lost-direct", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "notice"u8),
                new RecipientTarget("merchants/acme"), PushOptions.Default, Subject: "payments/payment-17");

            var call = push.EnqueueAsync(notification, ct).AsTask();
            var delivery = broker.DeliverAsync(ct);
            if (await Task.WhenAny(delivery, call).WaitAsync(ct) == call) {
                await call;
                throw new InvalidOperationException("Dispatch returned before the worker could receive the request.");
            }

            await delivery;
            var dropped = await broker.DropNextReplyAsync(ct);
            var request = Assert.Single(broker.Requests);
            Assert.Equal(PushConstants.Contracts.Send, request.RoutingKey);
            Assert.Equal(request.Properties.CorrelationId, dropped.Properties.CorrelationId);
            var tag = request.DeliveryTag;
            Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));

            async Task<SchemataJobExecution> ReadExecutionAsync() {
                await using var read = worker.Services.CreateAsyncScope();
                var database = read.ServiceProvider.GetRequiredService<ScheduleDbContext>();
                return Assert.Single(await database.Executions.AsNoTracking().ToArrayAsync(ct));
            }

            var pending = await ReadExecutionAsync();
            Assert.Equal(PushDispatchJob.JobKey, pending.JobKey);
            Assert.Equal(notification.Subject, pending.Subject);
            Assert.Equal(ExecutionState.Pending, pending.State);
            Assert.Equal(now.UtcDateTime, pending.StartTime);

            clock.Advance(TimeSpan.FromSeconds(3));
            var failure = await Assert.ThrowsAsync<RequestDispatchException>(() => broker.ObserveDispatchAsync(call, ct));
            Assert.Equal(DispatchOutcome.Unknown, failure.Outcome);
            var retained = await ReadExecutionAsync();
            Assert.Equal(pending.Uid, retained.Uid);
            Assert.Equal(ExecutionState.Pending, retained.State);
            Assert.Single(broker.Requests);
            Assert.DoesNotContain(tag, broker.Rejections);
            Assert.Empty(warnings.WarningIds);
            Assert.Null(sent);
            transport.VerifyNoOtherCalls();

            await worker.Dispatcher.DispatchPendingAsync(ct);
            Assert.NotNull(sent);
            Assert.Equal(receiver, sent.Delivery.Endpoint);
            Assert.Equal("notice"u8.ToArray(), sent.Delivery.Content.Bytes.ToArray());
            Assert.Equal(ExecutionState.Succeeded, (await ReadExecutionAsync()).State);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Receiving_Side_Execution_Never_Calls_Public_Dispatcher(bool hasScheduler) {
        var now       = new DateTimeOffset(2026, 7, 1, 11, 0, 0, TimeSpan.Zero);
        var ep        = new PushEndpoint("observed", "pushSubscriptions/1", Guid.NewGuid());
        var outbound  = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        var transport = new Mock<IPushTransport>();
        transport.Setup(t => t.TrySendAsync(It.IsAny<PushAttempt>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(new TransportResult(TransportStatus.Accepted, Receipt: "rcpt"));

        var notification = new PushNotification("n-recv", PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "msg"u8), new FixedTarget([new(ep.Reference, ep.Version)]), PushOptions.Default, "reports/nested");
        var request      = new SendPushRequest(notification, PushMode.Scheduled, now, now.AddHours(2));

        if (!hasScheduler) {
            var logger   = new WarningRecorder();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(new MutableTimeProvider(now));
            services.AddKeyedSingleton("observed", transport.Object);
            UseBindings(services, ep);
            services.AddSingleton<ILogger<SendPushHandler>>(logger);
            services.AddSchemataPush();
            services.AddSingleton(outbound.Object);
            await using var provider = services.BuildServiceProvider();
            var executor = provider.GetRequiredService<IRequestExecutor>();

            var result = Assert.IsType<PushExecuted>(await executor.StartAsync<SendPushRequest, PushResult>(request, provider, CancellationToken.None));
            Assert.Equal("scheduler_unavailable", result.FallbackReason);
            Assert.Equal([PushConstants.SchedulerUnavailable], logger.WarningIds);
            outbound.VerifyNoOtherCalls();
            return;
        }

        await using var harness = await SqliteScheduleHarness.CreateAsync(now, services => {
            services.AddKeyedSingleton("observed", transport.Object);
            UseBindings(services, ep);
            services.AddSingleton(outbound.Object);
        });
        var exec = harness.Services.GetRequiredService<IRequestExecutor>();
        var accepted = Assert.IsType<PushAccepted>(await exec.StartAsync<SendPushRequest, PushResult>(request, harness.Services, CancellationToken.None));
        Assert.Equal("reports/nested", accepted.Operation.Metadata?.Subject);
        outbound.VerifyNoOtherCalls();
    }

}
