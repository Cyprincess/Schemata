using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Common;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Integration.Tests.Fixtures;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.StandardWebhooks.Features;
using Schemata.Push.StandardWebhooks.Integration.Tests.Fixtures;
using Schemata.Push.StandardWebhooks.Tests;
using Schemata.Push.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.StandardWebhooks.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class StandardWebhookRecheckShould
{
    private static readonly PushVerificationPolicy Policy = new(TimeSpan.FromHours(6), 3, TimeSpan.FromMinutes(5), TimeSpan.FromHours(1));

    [Theory]
    [InlineData("verified")]
    [InlineData("recovered")]
    [InlineData("throttled")]
    [InlineData("throttled-interrupted")]
    [InlineData("duplicate-declared")]
    [InlineData("duplicate-interrupted")]
    [InlineData("key-unavailable")]
    [InlineData("derivation-unavailable")]
    public async Task Dispatch_The_Effective_Key_Once_Per_Revision_And_Respect_The_Follow_Up_Bound(string scenario) {
        var recovery = scenario == "recovered";
        var retryBound = scenario is not ("verified" or "recovered");
        var deferred = scenario is "key-unavailable" or "derivation-unavailable";
        const string effective = "app.push-verification";
        using var key = StandardWebhookHmacKey.FromEncodedSecret("test", WebhookVectors.Secret);
        var requests = 0;
        var business = 0;
        var keysUnavailable = false;
        var keys = new Mock<IStandardWebhookKeys>(MockBehavior.Strict);
        var signer = new Mock<IStandardWebhookV1VerificationKey>(MockBehavior.Strict);
        signer.SetupGet(value => value.Id).Returns(key.Id);
        signer.Setup(value => value.SignHmacAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns((ReadOnlyMemory<byte> prefix, ReadOnlyMemory<byte> body, CancellationToken ct) => key.SignHmacAsync(prefix, body, ct));
        signer.Setup(value => value.ChallengeMacAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string challenge, CancellationToken ct) => scenario == "derivation-unavailable" && Volatile.Read(ref requests) > 1
                ? ValueTask.FromException<ReadOnlyMemory<byte>>(new InvalidOperationException("proof source unavailable"))
                : key.ChallengeMacAsync(challenge, ct));
        var snapshot = new StandardWebhookKeySet(Guid.NewGuid(), signer.Object, []);
        keys.Setup(value => value.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
            .Returns(() => Volatile.Read(ref keysUnavailable)
                ? ValueTask.FromException<StandardWebhookKeySet?>(new InvalidOperationException("external key source unavailable"))
                : ValueTask.FromResult<StandardWebhookKeySet?>(snapshot));
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (!context.Request.Headers.TryGetValue(StandardWebhookConstants.Headers.Challenge, out var challenge)) {
                Interlocked.Increment(ref business);
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            var count = Interlocked.Increment(ref requests);
            if (recovery && count == 2) {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            var proof = await StandardWebhookVerificationShould.ProofAsync(key, challenge.ToString());
            if (retryBound && count > 1) {
                context.Response.Headers.RetryAfter = "7200";
                if (scenario.StartsWith("duplicate-", StringComparison.Ordinal)) {
                    context.Response.Headers.Append(StandardWebhookConstants.Headers.ChallengeResponse, proof);
                    context.Response.Headers.Append(StandardWebhookConstants.Headers.ChallengeResponse, proof);
                    await WebhookResponseServer.WriteUnavailableBodyAsync(context, scenario["duplicate-".Length..]);
                    return;
                }
                if (scenario != "derivation-unavailable") {
                    Volatile.Write(ref keysUnavailable, scenario == "key-unavailable");
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    if (scenario == "throttled-interrupted") {
                        await WebhookResponseServer.WriteUnavailableBodyAsync(context, "interrupted");
                    }
                    return;
                }
            }
            context.Response.Headers[StandardWebhookConstants.Headers.ChallengeResponse] = proof;
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        var clock = new PushSchedulingFixture.MutableTimeProvider(WebhookVectors.When);
        using var http = peer.CreateClient();
        await using var harness = await PushSchedulingFixture.SqliteScheduleHarness.CreateAsync(clock, services => {
            services.Configure<SchemataSchedulingOptions>(options => options.MaxConcurrentExecutions = 1);
            AddVerification(services, http);
            if (recovery) services.AddKeyedScoped<IPushTransport, StandardWebhookTransport>(StandardWebhookConstants.Provider);
            if (deferred) services.AddSingleton(keys.Object);
        });
        harness.Services.GetRequiredService<IScheduledJobRegistry>().Register<VerifyPushSubscriptionJob>(effective);
        var endpoint = await ManagedPushHost.EnrollAsync(harness.Services, StandardWebhookConstants.Provider, WebhookVectors.EndpointId,
            peer.Address.OriginalString, credentials: new() { ["whsec"] = WebhookVectors.Secret });
        await using var scope = harness.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var verified = await services.GetRequiredService<StandardWebhookVerification>().VerifyAsync(endpoint);
        Assert.Equal(PushVerificationStatus.Verified, verified.Status);
        var initialRevision = Assert.IsType<Guid>(verified.Revision);
        if (recovery) {
            verified = await StandardWebhookVerificationShould.VerifyAsync(harness.Services, endpoint);
            Assert.Equal(PushVerificationStatus.Failed, verified.Status);
            Assert.Equal("endpoint-verification-paused", (await StandardWebhookVerificationShould.SendAsync(harness.Services, endpoint)).Result.Reason);
            Assert.Equal(0, Volatile.Read(ref business));
        }
        var revision = Assert.IsType<Guid>(verified.Revision);
        var scheduler = services.GetRequiredService<PushVerificationScheduler>();
        var parent = new AdviceContext(services);
        var due = clock.GetUtcNow().AddHours(1);
        var failedChecks = retryBound || recovery ? 1 : 0;
        var firstDue = recovery ? due.AddMinutes(-1) : due;
        var first = Assert.IsType<SchemataJobExecution>((await scheduler.ScheduleAsync(endpoint, initialRevision, failedChecks, firstDue, parent)).Execution);
        var second = Assert.IsType<SchemataJobExecution>((await scheduler.ScheduleAsync(endpoint, revision, failedChecks, due, parent)).Execution);
        var db = services.GetRequiredService<PushSchedulingFixture.ScheduleDbContext>();
        await harness.Dispatcher.DispatchPendingAsync(default);
        Assert.Equal(recovery ? 2 : 1, requests);
        if (recovery) {
            clock.Set(firstDue);
            await harness.Dispatcher.DispatchPendingAsync(default);
            var rows = await db.Executions.AsNoTracking().ToListAsync();
            Assert.Equal(2, rows.Count);
            var stale = Assert.Single(rows, row => row.Uid == first.Uid);
            var staleOutput = Assert.IsType<PushVerificationOutput>(
                JsonSerializer.Deserialize<PushVerificationOutput>(Assert.IsType<string>(stale.Output), SchemataJson.Default));
            Assert.Equal(PushVerificationStatus.Stale, staleOutput.Status);
            Assert.Null(staleOutput.NextExecution);
            Assert.Null(Assert.Single(rows, row => row.Uid == second.Uid).Output);
            Assert.Equal(2, requests);
            Assert.Equal(0, Volatile.Read(ref business));
        }
        clock.Set(due);
        await harness.Dispatcher.DispatchPendingAsync(default);

        var originals = db.Executions.AsNoTracking().Where(row => row.Uid == first.Uid || row.Uid == second.Uid);
        var followUps = db.Executions.AsNoTracking().Where(row => row.Uid != first.Uid && row.Uid != second.Uid);
        var completed = await originals.ToListAsync();
        Assert.Equal(2, completed.Count);
        Assert.All(completed, row => Assert.Equal(effective, row.JobKey));
        var outputs = completed.Select(row => JsonSerializer.Deserialize<PushVerificationOutput>(row.Output!, SchemataJson.Default)!).ToArray();
        Assert.Null(Assert.Single(outputs, row => row.Status == PushVerificationStatus.Stale).NextExecution);
        var observed = Assert.Single(outputs, row => row.Status != PushVerificationStatus.Stale);
        Assert.Equal(deferred ? PushVerificationStatus.Deferred : retryBound ? PushVerificationStatus.Failed : PushVerificationStatus.Verified, observed.Status);
        if (deferred) Assert.Equal(scenario == "key-unavailable" ? "key-lookup-failed" : "challenge-derivation-failed", observed.Reason);
        else if (retryBound) Assert.Equal(scenario.StartsWith("duplicate-", StringComparison.Ordinal) ? "challenge-mismatch" : "remote-verification-failed", observed.Reason);
        Assert.Equal(recovery ? 3 : 2, requests);

        var following = Assert.Single(await followUps.ToListAsync());
        Assert.Equal(Assert.IsType<string>(observed.NextExecution), following.CanonicalName);
        Assert.Equal(effective, following.JobKey);
        Assert.Equal(due.UtcDateTime + (retryBound ? TimeSpan.FromHours(2) : Policy.Interval), following.StartTime);
        Assert.DoesNotContain(peer.Address.OriginalString, following.ArgsJson!);
        Assert.DoesNotContain(WebhookVectors.Secret, following.ArgsJson!);
        var next = Assert.IsType<PushVerificationArgs>(JsonSerializer.Deserialize<PushVerificationArgs>(following.ArgsJson!, SchemataJson.Default));
        Assert.Equal(endpoint, next.Endpoint);
        Assert.Equal(retryBound ? 2 : 0, next.FailedChecks);
        var row = await services.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint);
        Assert.NotNull(row);
        Assert.Equal(services.GetRequiredService<PushBindingStateStore>().Read(row).Revision, next.VerificationRevision);
        if (recovery) {
            Assert.Equal(0, Volatile.Read(ref business));
            Assert.Equal(TransportStatus.Accepted, (await StandardWebhookVerificationShould.SendAsync(harness.Services, endpoint)).Result.Status);
        }
        if (deferred) {
            Volatile.Write(ref keysUnavailable, false);
            clock.Advance(TimeSpan.FromHours(1));
            await harness.Dispatcher.DispatchPendingAsync(default);
            Assert.Equal(2, requests);
        } else if (retryBound) {
            clock.Advance(TimeSpan.FromHours(2));
            await harness.Dispatcher.DispatchPendingAsync(default);
            var last = await db.Executions.AsNoTracking().SingleAsync(row => row.Uid == following.Uid);
            var output = Assert.IsType<PushVerificationOutput>(JsonSerializer.Deserialize<PushVerificationOutput>(last.Output!, SchemataJson.Default));
            Assert.Equal("recheck-budget-exhausted", output.NextScheduleReason);
            Assert.Null(output.NextExecution);
            Assert.Equal(following.Uid, Assert.Single(await followUps.ToListAsync()).Uid);
            Assert.Equal(3, requests);
        } else {
            var canceled = await services.GetRequiredService<IOperationService>().CancelAsync(following.CanonicalName!);
            Assert.Equal(1, canceled.Error?.Code);
            clock.Advance(Policy.Interval);
            await harness.Dispatcher.DispatchPendingAsync(default);
            Assert.Equal(recovery ? 3 : 2, requests);
        }
        Assert.Equal(recovery ? 1 : 0, Volatile.Read(ref business));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pause_Or_Retire_The_Current_Managed_Endpoint_Without_Replaying_A_Reclaimed_Job(bool gone) {
        using var key = StandardWebhookHmacKey.FromEncodedSecret("test", WebhookVectors.Secret);
        var probes = 0;
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (Interlocked.Increment(ref probes) > 1) {
                context.Response.StatusCode = gone ? StatusCodes.Status410Gone : StatusCodes.Status503ServiceUnavailable;
                return;
            }
            var challenge = context.Request.Headers[StandardWebhookConstants.Headers.Challenge].ToString();
            context.Response.Headers[StandardWebhookConstants.Headers.ChallengeResponse] =
                await StandardWebhookVerificationShould.ProofAsync(key, challenge);
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        using var http = peer.CreateClient();
        var notices = new System.Collections.Generic.List<(PushEndpoint, string)>();
        var observer = new Mock<IStandardWebhookPauseObserver>();
        observer.Setup(value => value.PausedAsync(It.IsAny<PushEndpoint>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((PushEndpoint binding, string reason, CancellationToken _) => {
                notices.Add((binding, reason));
                return ValueTask.CompletedTask;
            });
        await using var host = await StandardWebhookVerificationShould.StartAsync(http, services => {
            services.AddKeyedSingleton(StandardWebhookConstants.Provider, Policy);
            services.AddSingleton(observer.Object);
        });
        var endpoint = await StandardWebhookVerificationShould.EnrollAsync(host, peer.Address);
        var confirmed = await StandardWebhookVerificationShould.VerifyAsync(host, endpoint);
        var revision = Assert.IsType<Guid>(confirmed.Revision);
        await using var scope = host.Services.CreateAsyncScope();
        var parent = new AdviceContext(scope.ServiceProvider);
        var execution = new SchemataJobExecution { State = ExecutionState.Running, Attempt = 2 };
        var context = new JobContext {
            ArgsJson = JsonSerializer.Serialize(new PushVerificationArgs(endpoint, "users/alice", revision, 0), SchemataJson.Default), Execution = execution,
        };
        var job = new VerifyPushSubscriptionJob();
        var unknown = await Assert.ThrowsAsync<InvalidOperationException>(() => job.ExecuteAsync(context, parent, default));
        Assert.Equal("Push verification outcome is unknown.", unknown.Message);
        Assert.Null(execution.Output);
        Assert.Equal(1, probes);
        execution.Attempt = 1;
        await job.ExecuteAsync(context, parent, default);
        var output = Assert.IsType<PushVerificationOutput>(JsonSerializer.Deserialize<PushVerificationOutput>(execution.Output!, SchemataJson.Default));
        Assert.Equal(PushVerificationStatus.Failed, output.Status);
        Assert.Equal(gone ? "endpoint-gone" : "remote-verification-failed", output.Reason);
        Assert.Equal(gone ? null : "scheduler-not-installed", output.NextScheduleReason);
        Assert.Null(output.NextExecution);
        await job.ExecuteAsync(context, parent, default);
        var replay = Assert.IsType<PushVerificationOutput>(JsonSerializer.Deserialize<PushVerificationOutput>(execution.Output!, SchemataJson.Default));
        Assert.Equal(PushVerificationStatus.Stale, replay.Status);
        if (gone) {
            Assert.Empty(notices);
            var report = Assert.IsType<PushExecuted>(await scope.ServiceProvider.GetRequiredService<IPushService>().SendAsync(new PushNotification(
                "after-retirement", PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{}"u8),
                new FixedTarget([new(endpoint.Reference, endpoint.Version)]), PushOptions.Default))).Report;
            Assert.Equal(PushSummary.Unmatched, report.Summary);
            Assert.Empty(report.Outcomes);
        } else {
            Assert.Equal((endpoint, "remote-verification-failed"), Assert.Single(notices));
            var later = await StandardWebhookVerificationShould.SendAsync(host, endpoint);
            Assert.Equal("endpoint-verification-paused", later.Result.Reason);
            Assert.Null(later.Attempt);
        }
        Assert.Equal(2, probes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Do_Not_Schedule_Or_Notify_After_A_Current_Or_Superseded_Gone(bool superseded) {
        using var key = StandardWebhookHmacKey.FromEncodedSecret("test", WebhookVectors.Secret);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = TimeSpan.FromSeconds(8);
        var probes = 0;
        var business = 0;
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (!context.Request.Headers.TryGetValue(StandardWebhookConstants.Headers.Challenge, out var challenge)) {
                Interlocked.Increment(ref business);
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            if (Interlocked.Increment(ref probes) == 2) {
                if (superseded) {
                    arrived.TrySetResult();
                    await release.Task.WaitAsync(limit, context.RequestAborted);
                }
                context.Response.StatusCode = StatusCodes.Status410Gone;
                if (!superseded) await WebhookResponseServer.WriteUnavailableBodyAsync(context, "declared");
                return;
            }
            context.Response.Headers[StandardWebhookConstants.Headers.ChallengeResponse] =
                await StandardWebhookVerificationShould.ProofAsync(key, challenge.ToString());
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        using var http = peer.CreateClient(concurrency: 2, acquireTimeout: TimeSpan.Zero);
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        var observer = new Mock<IStandardWebhookPauseObserver>(MockBehavior.Strict);
        await using var host = await StandardWebhookVerificationShould.StartAsync(http, services => {
            services.AddKeyedSingleton(StandardWebhookConstants.Provider, Policy);
            services.AddSingleton(scheduler.Object);
            services.AddSingleton(observer.Object);
        });
        var endpoint = await StandardWebhookVerificationShould.EnrollAsync(host, peer.Address);
        var initial = await StandardWebhookVerificationShould.VerifyAsync(host, endpoint);
        Assert.Equal(PushVerificationStatus.Verified, initial.Status);
        await using var scope = host.Services.CreateAsyncScope();
        var execution = new SchemataJobExecution { State = ExecutionState.Running, Attempt = 1 };
        var check = new VerifyPushSubscriptionJob().ExecuteAsync(
            CheckContext(execution, endpoint, Assert.IsType<Guid>(initial.Revision)), new AdviceContext(scope.ServiceProvider), default);
        try {
            if (superseded) {
                await arrived.Task.WaitAsync(limit);
                var fresh = await StandardWebhookVerificationShould.VerifyAsync(host, endpoint).WaitAsync(limit);
                Assert.Equal(PushVerificationStatus.Verified, fresh.Status);
            }
        } finally {
            release.TrySetResult();
            await check.WaitAsync(limit);
        }

        var output = Assert.IsType<PushVerificationOutput>(
            JsonSerializer.Deserialize<PushVerificationOutput>(Assert.IsType<string>(execution.Output), SchemataJson.Default));
        Assert.Equal(superseded ? PushVerificationStatus.Stale : PushVerificationStatus.Failed, output.Status);
        Assert.Equal(superseded ? "verification-stale" : "endpoint-gone", output.Reason);
        Assert.Null(output.NextExecution);
        Assert.Null(output.NextScheduleReason);
        scheduler.VerifyNoOtherCalls();
        observer.VerifyNoOtherCalls();

        var report = await StandardWebhookVerificationShould.SendReportAsync(host.Services, endpoint);
        if (superseded) {
            Assert.Equal(TransportStatus.Accepted, Assert.Single(report.Outcomes).Result.Status);
        } else {
            Assert.Equal(PushSummary.Unmatched, report.Summary);
            Assert.Empty(report.Outcomes);
        }
        Assert.Equal(superseded ? 1 : 0, Volatile.Read(ref business));
        Assert.Equal(superseded ? 3 : 2, Volatile.Read(ref probes));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(200, false)]
    [InlineData(429, false)]
    [InlineData(410, false)]
    [InlineData(429, true)]
    [InlineData(410, true)]
    public async Task Cancel_A_Running_Check_Without_Granting_Or_Scheduling_And_Settle_Only_Current_Failure_Headers(int status, bool superseded) {
        using var key = StandardWebhookHmacKey.FromEncodedSecret("test", WebhookVectors.Secret);
        using var caller = new CancellationTokenSource();
        var probes = 0;
        var business = 0;
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (!context.Request.Headers.TryGetValue("webhook-challenge", out var challenge)) {
                Interlocked.Increment(ref business);
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            var check = Interlocked.Increment(ref probes);
            if (check == 2 && status == 0) {
                await context.Request.Body.CopyToAsync(System.IO.Stream.Null, context.RequestAborted);
                context.Abort();
                return;
            }
            if (check != 1 || status != 200) {
                context.Response.Headers["webhook-challenge-response"] = await StandardWebhookVerificationShould.ProofAsync(key, challenge.ToString());
            }
            context.Response.StatusCode = check == 2 ? status : StatusCodes.Status204NoContent;
            if (check == 2) {
                if (status == 429) context.Response.Headers.RetryAfter = "7200";
                await WebhookResponseServer.WriteUnavailableBodyAsync(context, "declared");
            }
        });
        using var http = peer.CreateClient();
        Func<Task>? supersede = null;
        var boundary = CancelOnResponse(http, caller, () => supersede?.Invoke() ?? Task.CompletedTask, beforeHeaders: status == 0);
        await using var harness = await PushSchedulingFixture.SqliteScheduleHarness.CreateAsync(WebhookVectors.When, services => {
            AddVerification(services, boundary);
            services.AddKeyedScoped<IPushTransport, StandardWebhookTransport>(StandardWebhookConstants.Provider);
        });
        var endpoint = await EnrollAsync(harness.Services, peer.Address);
        var initial = await StandardWebhookVerificationShould.VerifyAsync(harness.Services, endpoint);
        Assert.Equal(status == 200 ? PushVerificationStatus.Failed : PushVerificationStatus.Verified, initial.Status);
        if (superseded) {
            supersede = async () =>
                Assert.Equal(PushVerificationStatus.Verified, (await StandardWebhookVerificationShould.VerifyAsync(harness.Services, endpoint)).Status);
        }

        await using var scope = harness.Services.CreateAsyncScope();
        var execution = new SchemataJobExecution { State = ExecutionState.Running, Attempt = 1 };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new VerifyPushSubscriptionJob().ExecuteAsync(
            CheckContext(execution, endpoint, Assert.IsType<Guid>(initial.Revision)), new AdviceContext(scope.ServiceProvider), caller.Token));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.Null(execution.Output);
        Assert.False(await scope.ServiceProvider.GetRequiredService<PushSchedulingFixture.ScheduleDbContext>().Executions.AnyAsync());

        var report = await StandardWebhookVerificationShould.SendReportAsync(harness.Services, endpoint);
        var stillVerified = superseded || status == 0;
        if (stillVerified) {
            Assert.Equal(TransportStatus.Accepted, Assert.Single(report.Outcomes).Result.Status);
        } else if (status == 410) {
            Assert.Equal(PushSummary.Unmatched, report.Summary);
            Assert.Empty(report.Outcomes);
        } else {
            var outcome = Assert.Single(report.Outcomes);
            Assert.Equal(status == 429 ? "endpoint-verification-paused" : "endpoint-verification-pending", outcome.Result.Reason);
            Assert.Null(outcome.Attempt);
        }
        Assert.Equal(stillVerified ? 1 : 0, business);
        Assert.Equal(superseded ? 3 : 2, probes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Do_Not_Retire_On_A_Conflict_When_The_External_Key_Rotates_Before_Settlement_Retry(bool canceled) {
        using var key = StandardWebhookHmacKey.FromEncodedSecret("test", WebhookVectors.Secret);
        using var rotated = new StandardWebhookHmacKey("rotated", "different-external-signing-key"u8);
        using var caller = new CancellationTokenSource();
        var current = new StandardWebhookKeySet(Guid.NewGuid(), key, []);
        var source = new Mock<IStandardWebhookKeys>(MockBehavior.Strict);
        source.Setup(value => value.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Volatile.Read(ref current));
        var probes = 0;
        var business = 0;
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (!context.Request.Headers.TryGetValue("webhook-challenge", out var challenge)) {
                Interlocked.Increment(ref business);
            } else {
                var check = Interlocked.Increment(ref probes);
                if (check == 2) {
                    context.Response.StatusCode = StatusCodes.Status410Gone;
                    if (canceled) await WebhookResponseServer.WriteUnavailableBodyAsync(context, "declared");
                    return;
                }
                context.Response.Headers["webhook-challenge-response"] =
                    await StandardWebhookVerificationShould.ProofAsync(check == 1 ? key : rotated, challenge.ToString());
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        using var http = peer.CreateClient();
        var retirements = 0;
        Func<PushEndpoint, Guid, Task>? concurrentChange = null;
        var policy = new Mock<IPushSubscriptionMembershipPolicy>(MockBehavior.Strict);
        policy.Setup(value => value.AuthorizeJoinAsync(It.IsAny<ClaimsPrincipal?>(), "users/alice", StandardWebhookConstants.Provider,
                It.Is<IReadOnlyList<string>>(channels => channels.SequenceEqual(new[] { "ops" })),
                It.Is<IReadOnlyList<string>>(topics => topics.Count == 0), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);
        await using var host = await StandardWebhookVerificationShould.StartAsync(
            ManagedPushHost.HttpFactory(canceled ? CancelOnResponse(http, caller) : http), services => {
            services.AddSingleton(source.Object);
            services.AddSingleton(policy.Object);
            services.AddScoped<ISubscriptionTargets>(sp => {
                var real = sp.GetRequiredService<SubscriptionTargets<SchemataPushSubscription>>();
                var boundary = new Mock<ISubscriptionTargets>(MockBehavior.Strict);
                boundary.Setup(value => value.FindAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
                    .Returns((PushEndpoint endpoint, CancellationToken ct) => real.FindAsync(endpoint, ct));
                boundary.Setup(value => value.FindAsync(It.IsAny<PushEndpoint>(), It.IsAny<PushTarget?>(), It.IsAny<CancellationToken>()))
                    .Returns((PushEndpoint endpoint, PushTarget? audience, CancellationToken ct) => ((ISubscriptionTargets)real).FindAsync(endpoint, audience, ct));
                boundary.Setup(value => value.ResolveAsync(It.IsAny<FixedTarget>(), It.IsAny<ImmutableArray<string>>(), It.IsAny<CancellationToken>()))
                    .Returns((FixedTarget target, ImmutableArray<string> providers, CancellationToken ct) => real.ResolveAsync(target, providers, ct));
                boundary.Setup(value => value.CheckAsync(It.IsAny<PushEndpoint>(), It.IsAny<PushTarget?>(), It.IsAny<CancellationToken>()))
                    .Returns((PushEndpoint endpoint, PushTarget? audience, CancellationToken ct) => real.CheckAsync(endpoint, audience, ct));
                boundary.Setup(value => value.RetireAsync(It.IsAny<PushEndpoint>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                    .Returns(async (PushEndpoint endpoint, Guid timestamp, CancellationToken ct) => {
                        if (Interlocked.Increment(ref retirements) == 1 && concurrentChange is { } change) await change(endpoint, timestamp);
                        return await real.RetireAsync(endpoint, timestamp, ct);
                    });
                return boundary.Object;
            });
        });
        concurrentChange = async (endpoint, timestamp) => {
            await using var scope = host.Services.CreateAsyncScope();
            var manager = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            var owner = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "users/alice")], "Test"));
            var joined = await manager.JoinChannelAsync(owner, endpoint.Reference, endpoint.Version, timestamp, "ops");
            Assert.Equal(["ops"], joined.Channels);
            Assert.NotEqual(timestamp, joined.Timestamp);
            Volatile.Write(ref current, new(Guid.NewGuid(), rotated, []));
        };
        var endpoint = await StandardWebhookVerificationShould.EnrollAsync(host, peer.Address);
        Assert.Equal(PushVerificationStatus.Verified, (await StandardWebhookVerificationShould.VerifyAsync(host, endpoint)).Status);

        await using var verification = host.Services.CreateAsyncScope();
        var pending = verification.ServiceProvider.GetRequiredService<StandardWebhookVerification>().VerifyAsync(endpoint, caller.Token).AsTask();
        if (canceled) {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.Equal(caller.Token, error.CancellationToken);
        } else {
            Assert.Equal(PushVerificationStatus.Stale, (await pending).Status);
        }

        Assert.Equal(1, retirements);
        Assert.Equal("endpoint-verification-pending", (await StandardWebhookVerificationShould.SendAsync(host, endpoint)).Result.Reason);
        Assert.Equal(0, business);
        Assert.Equal(PushVerificationStatus.Verified, (await StandardWebhookVerificationShould.VerifyAsync(host, endpoint)).Status);
        Assert.Equal(TransportStatus.Accepted, (await StandardWebhookVerificationShould.SendAsync(host, endpoint)).Result.Status);
        Assert.Equal(1, business);
        Assert.Equal(3, probes);
    }

    [Theory]
    [InlineData(204, false)]
    [InlineData(410, false)]
    [InlineData(429, false)]
    [InlineData(429, true)]
    public async Task Defer_A_Response_After_A_Membership_Conflict_When_External_Keys_Cannot_Be_Revalidated(int status, bool cancel) {
        using var key = StandardWebhookHmacKey.FromEncodedSecret("test", WebhookVectors.Secret);
        using var caller = new CancellationTokenSource();
        var snapshot = new StandardWebhookKeySet(Guid.NewGuid(), key, []);
        var probes = 0;
        var responseChecks = 0;
        var conflictPending = 0;
        var lookupTimedOut = false;
        var membershipStamp = Guid.Empty;
        Func<PushEndpoint, Guid, Task>? join = null;
        var keys = new Mock<IStandardWebhookKeys>(MockBehavior.Strict);
        keys.Setup(value => value.GetAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
            .Returns(async (PushEndpoint _, CancellationToken ct) => {
                if (Volatile.Read(ref probes) == 2) {
                    switch (Interlocked.Increment(ref responseChecks)) {
                        case 1:
                            Interlocked.Exchange(ref conflictPending, 1);
                            break;
                        case 2:
                            if (status == 429) {
                                try {
                                    await Task.Delay(Timeout.InfiniteTimeSpan, ct).WaitAsync(TimeSpan.FromSeconds(8));
                                } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                                    lookupTimedOut = true;
                                    if (cancel) caller.Cancel();
                                    throw;
                                }
                            }
                            throw new InvalidOperationException("external key source unavailable");
                    }
                }
                return snapshot;
            });

        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            var count = Interlocked.Increment(ref probes);
            if (count == 2) context.Response.Headers.RetryAfter = "7200";
            context.Response.StatusCode = count == 2 ? status : StatusCodes.Status204NoContent;
            if (context.Response.StatusCode == StatusCodes.Status204NoContent) {
                var challenge = context.Request.Headers[StandardWebhookConstants.Headers.Challenge].ToString();
                context.Response.Headers[StandardWebhookConstants.Headers.ChallengeResponse] =
                    await StandardWebhookVerificationShould.ProofAsync(key, challenge);
            }
        });
        using var http = peer.CreateClient();
        var clock = new PushSchedulingFixture.MutableTimeProvider(WebhookVectors.When);
        var membership = new Mock<IPushSubscriptionMembershipPolicy>(MockBehavior.Strict);
        membership.Setup(value => value.AuthorizeJoinAsync(It.IsAny<ClaimsPrincipal?>(), "users/alice", StandardWebhookConstants.Provider,
                It.Is<IReadOnlyList<string>>(channels => channels.SequenceEqual(new[] { "ops" })),
                It.Is<IReadOnlyList<string>>(topics => topics.Count == 0), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.CompletedTask);
        await using var harness = await PushSchedulingFixture.SqliteScheduleHarness.CreateAsync(clock, services => {
            AddVerification(services, http);
            services.Configure<SchemataSchedulingOptions>(options => options.MaxConcurrentExecutions = 1);
            services.AddSingleton(keys.Object);
            services.AddSingleton(membership.Object);
            services.AddScoped<ISubscriptionTargets>(sp => {
                var real = sp.GetRequiredService<SubscriptionTargets<SchemataPushSubscription>>();
                var boundary = new Mock<ISubscriptionTargets>(MockBehavior.Strict);
                boundary.Setup(value => value.FindAsync(It.IsAny<PushEndpoint>(), It.IsAny<CancellationToken>()))
                    .Returns(async (PushEndpoint endpoint, CancellationToken ct) => {
                        var row = await real.FindAsync(endpoint, ct);
                        if (row is not null && Interlocked.Exchange(ref conflictPending, 0) == 1) {
                            await join!(endpoint, row.Timestamp);
                        }
                        return row;
                    });
                boundary.Setup(value => value.RetireAsync(It.IsAny<PushEndpoint>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                    .Returns((PushEndpoint endpoint, Guid timestamp, CancellationToken ct) => real.RetireAsync(endpoint, timestamp, ct));
                return boundary.Object;
            });
        });
        join = async (endpoint, timestamp) => {
            await using var writer = harness.Services.CreateAsyncScope();
            var manager = writer.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            var owner = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "users/alice")], "Test"));
            var changed = await manager.JoinChannelAsync(owner, endpoint.Reference, endpoint.Version, timestamp, "ops");
            Assert.NotEqual(timestamp, changed.Timestamp);
            membershipStamp = changed.Timestamp;
        };

        var endpoint = await EnrollAsync(harness.Services, peer.Address);
        var initial = await StandardWebhookVerificationShould.VerifyAsync(harness.Services, endpoint);
        Assert.Equal(PushVerificationStatus.Verified, initial.Status);
        var revision = Assert.IsType<Guid>(initial.Revision);
        await using var scope = harness.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var parent = new AdviceContext(services);
        var db = services.GetRequiredService<PushSchedulingFixture.ScheduleDbContext>();

        if (cancel) {
            var execution = new SchemataJobExecution { State = ExecutionState.Running, Attempt = 1 };
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new VerifyPushSubscriptionJob().ExecuteAsync(CheckContext(execution, endpoint, revision), parent, caller.Token));
            Assert.Equal(caller.Token, error.CancellationToken);
            Assert.Null(execution.Output);
            Assert.False(await db.Executions.AnyAsync());
        } else {
            var due = clock.GetUtcNow();
            var scheduled = Assert.IsType<SchemataJobExecution>((await services.GetRequiredService<PushVerificationScheduler>()
                .ScheduleAsync(endpoint, revision, 0, due, parent)).Execution);
            await harness.Dispatcher.DispatchPendingAsync(default);
            var completed = await db.Executions.AsNoTracking().SingleAsync(row => row.Uid == scheduled.Uid);
            var output = Assert.IsType<PushVerificationOutput>(
                JsonSerializer.Deserialize<PushVerificationOutput>(Assert.IsType<string>(completed.Output), SchemataJson.Default));
            Assert.Equal(PushVerificationStatus.Deferred, output.Status);
            Assert.Equal("key-lookup-failed", output.Reason);
            var following = await db.Executions.AsNoTracking().SingleAsync(row => row.CanonicalName == output.NextExecution);
            Assert.Equal(due.UtcDateTime.AddHours(2), following.StartTime);
            clock.Advance(TimeSpan.FromHours(1));
            await harness.Dispatcher.DispatchPendingAsync(default);
            Assert.Equal(2, probes);
            clock.Advance(TimeSpan.FromHours(1));
            await harness.Dispatcher.DispatchPendingAsync(default);
            var recovered = await db.Executions.AsNoTracking().SingleAsync(row => row.Uid == following.Uid);
            Assert.Equal(PushVerificationStatus.Verified,
                JsonSerializer.Deserialize<PushVerificationOutput>(Assert.IsType<string>(recovered.Output), SchemataJson.Default)?.Status);
        }

        Assert.Equal(status == 429, lookupTimedOut);
        Assert.Equal(cancel ? 2 : 3, probes);
        var saved = await db.Subscriptions.AsNoTracking().SingleAsync(row => row.CanonicalName == endpoint.Reference);
        Assert.Equal(["ops"], saved.Channels);
        Assert.Equal(endpoint.Version, saved.BindingVersion);
        Assert.Null(saved.DeleteTime);
        if (cancel) Assert.NotEqual(membershipStamp, saved.Timestamp);
    }

    private static HttpMessageHandler CancelOnResponse(
        HttpMessageHandler http, CancellationTokenSource caller, Func<Task>? beforeCancel = null, bool beforeHeaders = false
    ) => new CancelOnResponseHandler(http, caller, beforeCancel, beforeHeaders);

    private sealed class CancelOnResponseHandler(
        HttpMessageHandler inner, CancellationTokenSource caller, Func<Task>? beforeCancel, bool beforeHeaders
    ) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
            try {
                return await base.SendAsync(request, ct);
            } catch (PushResponseBodyException evidence) when (!caller.IsCancellationRequested) {
                if (beforeCancel is not null) await beforeCancel();
                caller.Cancel();
                throw new OperationCanceledException("Canceled after observing headers.", evidence, caller.Token);
            } catch (HttpRequestException) when (beforeHeaders && !caller.IsCancellationRequested) {
                caller.Cancel();
                throw;
            }
        }
    }

    private static void AddVerification(IServiceCollection services, HttpMessageHandler http) {
        services.AddStandardWebhookSigning().AddSingleton(ManagedPushHost.HttpFactory(http));
        new EndpointVerificationFeature().ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        services.AddKeyedSingleton(StandardWebhookConstants.Provider, Policy);
    }

    private static Task<PushEndpoint> EnrollAsync(IServiceProvider services, Uri address) =>
        ManagedPushHost.EnrollAsync(services, StandardWebhookConstants.Provider, WebhookVectors.EndpointId, address.OriginalString,
            credentials: new() { ["whsec"] = WebhookVectors.Secret });

    private static JobContext CheckContext(SchemataJobExecution execution, PushEndpoint endpoint, Guid revision) => new() {
        ArgsJson = JsonSerializer.Serialize(new PushVerificationArgs(endpoint, "users/alice", revision, 0), SchemataJson.Default),
        Execution = execution,
    };

    [Fact]
    public async Task Defer_A_Check_When_The_Only_Http_Slot_Is_Occupied_Without_Pausing_The_Binding() {
        using var key = StandardWebhookHmacKey.FromEncodedSecret("test", WebhookVectors.Secret);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = 0;
        await using var peer = await WebhookResponseServer.StartAsync(async context => {
            if (HttpMethods.IsGet(context.Request.Method)) {
                entered.TrySetResult();
                await release.Task.WaitAsync(context.RequestAborted);
            } else if (context.Request.Headers.TryGetValue(StandardWebhookConstants.Headers.Challenge, out var challenge)) {
                Interlocked.Increment(ref probes);
                context.Response.Headers[StandardWebhookConstants.Headers.ChallengeResponse] =
                    await StandardWebhookVerificationShould.ProofAsync(key, challenge.ToString());
            }
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        });
        using var http = peer.CreateClient();
        await using var host = await StandardWebhookVerificationShould.StartAsync(http,
            services => services.AddKeyedSingleton(StandardWebhookConstants.Provider, Policy));
        var endpoint = await StandardWebhookVerificationShould.EnrollAsync(host, peer.Address);
        var initial = await StandardWebhookVerificationShould.VerifyAsync(host, endpoint);
        Assert.Equal(PushVerificationStatus.Verified, initial.Status);
        using var getClient = new HttpClient(http, disposeHandler: false);
        using var get = new HttpRequestMessage(HttpMethod.Get, peer.Address);
        var capacity = getClient.SendAsync(get);
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await using var scope = host.Services.CreateAsyncScope();
            var parent = new AdviceContext(scope.ServiceProvider);
            var execution = new SchemataJobExecution { State = ExecutionState.Running, Attempt = 1 };
            var args = new PushVerificationArgs(endpoint, "users/alice", Assert.IsType<Guid>(initial.Revision), 0);
            await new VerifyPushSubscriptionJob().ExecuteAsync(new JobContext {
                ArgsJson = JsonSerializer.Serialize(args, SchemataJson.Default), Execution = execution,
            }, parent, default);
            var output = Assert.IsType<PushVerificationOutput>(JsonSerializer.Deserialize<PushVerificationOutput>(execution.Output!, SchemataJson.Default));
            Assert.Equal(PushVerificationStatus.Deferred, output.Status);
            Assert.Equal("concurrency_limit_exceeded", output.Reason);
            Assert.Equal("scheduler-not-installed", output.NextScheduleReason);
            Assert.Equal(1, probes);
        } finally {
            release.TrySetResult();
            using var ignored = await capacity;
        }
        Assert.Equal(TransportStatus.Accepted, (await StandardWebhookVerificationShould.SendAsync(host, endpoint)).Result.Status);
        Assert.Equal(1, probes);
    }

    [Fact]
    public async Task Periodic_Configuration_Does_Not_Enable_Endpoint_Verification() {
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        var sentCount = 0;
        var http = ManagedPushHost.HttpFactory((request, _) => {
            Assert.False(request.Headers.Contains(StandardWebhookConstants.Headers.Challenge));
            Interlocked.Increment(ref sentCount);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        await using var host = await ManagedPushHost.StartAsync(schema =>
            schema.UsePush().AddStandardWebhooks().UseSymmetricSigning().UsePeriodicVerification(Policy), services => {
                services.AddSingleton(http);
                services.AddSingleton(scheduler.Object);
            });
        var endpoint = await StandardWebhookVerificationShould.EnrollAsync(host, WebhookVectors.Address);
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        Assert.Equal(TransportStatus.Accepted, (await StandardWebhookVerificationShould.SendAsync(host, endpoint)).Result.Status);

        var parent = new AdviceContext(services);
        var revision = Guid.NewGuid();
        var schedule = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.GetRequiredService<PushVerificationScheduler>().ScheduleAsync(endpoint, revision, 0, WebhookVectors.When, parent));
        Assert.Equal("Push subscription verification is not enabled.", schedule.Message);

        var execution = new SchemataJobExecution { State = ExecutionState.Running, Attempt = 1 };
        await new VerifyPushSubscriptionJob().ExecuteAsync(CheckContext(execution, endpoint, revision), parent, default);
        var output = Assert.IsType<PushVerificationOutput>(JsonSerializer.Deserialize<PushVerificationOutput>(execution.Output!, SchemataJson.Default));
        Assert.Equal((PushVerificationStatus.Rejected, "verification-not-enabled"), (output.Status, output.Reason));
        Assert.Null(output.NextExecution);
        scheduler.VerifyNoOtherCalls();
        Assert.Equal(1, sentCount);
    }
}
