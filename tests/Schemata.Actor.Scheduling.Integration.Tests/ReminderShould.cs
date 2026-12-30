using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Actor.Foundation;
using Schemata.Actor.Scheduling.Features;
using Schemata.Actor.Scheduling.Runtime;
using Schemata.Actor.Scheduling.Integration.Tests.Fixtures;
using Schemata.Actor.Skeleton;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Actor.Scheduling.Integration.Tests;

/// <summary>
///     Exercises the reminder pipeline end to end against a real <see cref="EfCoreRepository{TContext,TEntity}" />
///     over an in-memory SQLite database and the real <see cref="IScheduler" /> timer, proving the
///     bridge works with genuinely durable one-time and periodic schedules and locked delivery guards.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ReminderShould
{
    [Fact]
    public async Task Deliver_The_One_Time_Reminder_To_Its_Actor_Only_When_Due() {
        using var connection = OpenDatabase();
        var clock = new ObservedClock(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var receipt = new TaskCompletionSource<ReminderPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var root = await BuildHostAsync(connection, time: clock,
            configureActors: builder => builder.Register<RecordingActor>("due-recorder", receipt));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = root.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        await using var caller = root.CreateAsyncScope();
        var services = caller.ServiceProvider;
        var target = new ActorId("due-recorder", "reminder-1");
        var actors = services.GetRequiredService<IActorSystem>();

        await scheduler.StartAsync(ct);
        try {
            await dispatcher.StartAsync(ct);
            var sweepInterval = await clock.FirstTimer.WaitAsync(ct);
            var actor = await actors.GetAsync(target);
            var payload = new ReminderPayload("wake up");
            // The scheduler must wake the dispatcher before its periodic sweep can discover the row.
            var delay = sweepInterval / 2;
            await services.GetRequiredService<IActorReminders>().ScheduleAsync(target, payload, delay, "welcome", ct: ct);

            clock.Advance(delay - TimeSpan.FromTicks(1));
            Assert.Null(await actor.AskAsync<GetReceived, ReminderPayload?>(services, new(), ct: ct));

            clock.Advance(TimeSpan.FromTicks(1));
            Assert.Equal(payload, await receipt.Task.WaitAsync(ct));
            Assert.Equal(payload, await actor.AskAsync<GetReceived, ReminderPayload?>(services, new(), ct: ct));
        } finally {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await dispatcher.StopAsync(cleanup.Token);
            await scheduler.StopAsync(cleanup.Token);
            await actors.StopAsync(target).WaitAsync(cleanup.Token);
        }
    }

    [Fact]
    public async Task Reject_A_Reminder_When_Its_Closed_Job_Type_Is_Not_Registered() {
        using var connection = OpenDatabase();
        await using var root = await BuildHostAsync(connection, configureServices: services =>
            services.Configure<SchemataSchedulingOptions>(options =>
                options.Jobs.RemoveAll(job => job.JobType == typeof(ActorReminderJob<SchemataJob>))));
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(default);
        try {
            await using var scope = root.CreateAsyncScope();
            var reminders = scope.ServiceProvider.GetRequiredService<IActorReminders>();
            var target = new ActorId("recorder", "missing-job");
            await Assert.ThrowsAsync<FailedPreconditionException>(() =>
                reminders.ScheduleAsync(target, new ReminderPayload("never"), TimeSpan.FromHours(1), "welcome"));

            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Empty(await db.Jobs.AsNoTracking().ToListAsync());
            Assert.Empty(await db.Executions.AsNoTracking().ToListAsync());
        } finally {
            await scheduler.StopAsync(default);
        }
    }

    [Fact]
    public async Task Remapped_Reminder_Delivers_Only_The_Current_Version_And_Can_Be_Canceled() {
        using var connection = OpenDatabase();
        var clock = new MutableClock(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var root = await BuildHostAsync(connection, time: clock);
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(default);
        var target = new ActorId("recorder", "remapped");
        await using var scope = root.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var actors = services.GetRequiredService<IActorSystem>();
        try {
            var reminders = services.GetRequiredService<IActorReminders>();
            var db = services.GetRequiredService<TestDbContext>();
            await reminders.ScheduleAsync(target, new ReminderPayload("old"), TimeSpan.FromHours(1), "welcome");
            var old = await db.Jobs.AsNoTracking().SingleAsync();

            const string effectiveKey = "app.actor.reminder";
            var registry = services.GetRequiredService<IScheduledJobRegistry>();
            registry.Register<ActorReminderJob<SchemataJob>>(effectiveKey);
            var handle = await reminders.ScheduleAsync(target, new ReminderPayload("current"), TimeSpan.FromHours(1), "welcome");
            var current = await db.Jobs.AsNoTracking().SingleAsync();
            Assert.Equal(old.CanonicalName, current.CanonicalName);
            Assert.NotEqual(old.ScheduleVersion, current.ScheduleVersion);
            Assert.Equal(effectiveKey, current.JobKey);
            Assert.Equal(ExecutionState.Cancelled, (await db.Executions.AsNoTracking()
                .SingleAsync(row => row.ScheduleVersion == old.ScheduleVersion)).State);

            var actor = await actors.GetAsync(target);
            await services.GetRequiredService<ActorReminderJob<SchemataJob>>().ExecuteAsync(new() {
                Job = old.CanonicalName,
                JobKey = old.JobKey,
                Variables = old.Variables!,
                Execution = new() { ScheduleVersion = old.ScheduleVersion },
            }, new AdviceContext(services), default);
            Assert.Null(await actor.AskAsync<GetReceived, ReminderPayload?>(services, new()));

            clock.Advance(TimeSpan.FromHours(1));
            await root.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>().DispatchPendingAsync(default);
            Assert.Equal(new ReminderPayload("current"), await actor.AskAsync<GetReceived, ReminderPayload?>(services, new()));
            Assert.Equal(ExecutionState.Succeeded, (await db.Executions.AsNoTracking()
                .SingleAsync(row => row.ScheduleVersion == current.ScheduleVersion)).State);

            await reminders.CancelAsync(handle);
            Assert.Equal(JobState.Paused, (await db.Jobs.AsNoTracking().SingleAsync()).State);
        } finally {
            await scheduler.StopAsync(default);
            await actors.StopAsync(target);
        }
    }

    [Fact]
    public async Task Case_Only_Rekey_Rejects_Stale_Admission_And_Queued_Turn_Without_Pausing_The_Old_Owner() {
        using var connection = OpenDatabase();
        var state = new GatedActorState();
        await using var root = await BuildHostAsync(connection,
            configureActors: builder => builder.Register<GatedReminderActor>("gated", state));
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(default);
        await using var scope = root.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var actors = services.GetRequiredService<IActorSystem>();
        var target = new ActorId("gated", "case-rekey");
        try {
            var actor = await actors.GetAsync(target);
            var hold = actor.AskAsync<HoldTurn, bool>(services, new(), timeout: TimeSpan.FromSeconds(5)).AsTask();
            await state.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var reminders = services.GetRequiredService<IActorReminders>();
            var slot = await reminders.ScheduleAsync(target, new ReminderPayload("scheduled"), TimeSpan.FromHours(1), "welcome");
            var db = services.GetRequiredService<TestDbContext>();
            var original = await db.Jobs.AsNoTracking().SingleAsync();
            var pending = await db.Executions.AsNoTracking().SingleAsync();
            var fire = new ActorReminderFire(slot, original.CanonicalName!, original.ScheduleVersion);
            var messageContext = await MessageContexts.CaptureAsync(services);
            Assert.True(await actor.TellReminderAsync(services, new ReminderPayload("queued"), messageContext, fire));

            var registry = services.GetRequiredService<IScheduledJobRegistry>();
            registry.Register<ActorReminderJob<SchemataJob>>("SCHEMATA.ACTOR.REMINDER");
            registry.Register<RetiredReminderKeyJob>(ActorReminderJob<SchemataJob>.JobKey);

            // Stale work must be rejected before reading its payload variables.
            await services.GetRequiredService<ActorReminderJob<SchemataJob>>().ExecuteAsync(new() {
                Job = fire.Job,
                JobKey = original.JobKey,
                Execution = new() { ScheduleVersion = fire.Version },
            }, new AdviceContext(services), default);
            Assert.False(await actor.TellReminderAsync(services, new ReminderPayload("late"), messageContext, fire));
            await reminders.CancelAsync(slot);
            var unchanged = await db.Jobs.AsNoTracking().SingleAsync();
            Assert.Equal(JobState.Active, unchanged.State);
            Assert.Equal(original.ScheduleVersion, unchanged.ScheduleVersion);
            Assert.Equal(ExecutionState.Pending, (await db.Executions.AsNoTracking().SingleAsync(row => row.Uid == pending.Uid)).State);

            state.Release.SetResult();
            await hold;
            Assert.Empty(await actor.AskAsync<ReadPayloads, ReminderPayload[]>(services, new(), timeout: TimeSpan.FromSeconds(5)));
        } finally {
            state.Release.TrySetResult();
            await scheduler.StopAsync(default);
            await actors.StopAsync(target);
        }
    }

    private sealed class RetiredReminderKeyJob : IScheduledJob
    {
        public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) =>
            throw new InvalidOperationException("This case must not dispatch the pending occurrence.");
    }

    [Fact]
    public async Task Update_And_Cancel_Only_The_Matching_Reminder_With_Consumer_Names() {
        using var connection = OpenDatabase();
        await using var root = await BuildHostAsync(connection);
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(CancellationToken.None);
        try {
            var reminders   = root.GetRequiredService<IActorReminders>();
            var target      = new ActorId("recorder", "a-b");
            var otherTarget = new ActorId("recorder", "a");
            await reminders.ScheduleAsync(target, new ReminderPayload("first"), TimeSpan.FromHours(1), "c");
            await reminders.ScheduleAsync(otherTarget, new ReminderPayload("other"), TimeSpan.FromHours(1), "b-c");

            Guid    original;
            string? originalName;
            await using (var scope = root.CreateAsyncScope()) {
                var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
                var jobs     = await database.Jobs.AsNoTracking().ToListAsync();
                Assert.Equal(2, jobs.Count);
                var job = Assert.Single(jobs, row => row.Variables!["actorKey"] == target.Key);
                original     = job.Uid;
                originalName = job.Name;
                Assert.Equal($"consumer-{job.Uid:N}", job.Name);
                Assert.Equal("tests.reminder.payload", job.Variables!["payloadKey"]);
                Assert.DoesNotContain("payloadType", job.Variables.Keys);
                Assert.Equal(new ActorReminderKey(target.Type, target.Key, "c"),
                    JsonSerializer.Deserialize<ActorReminderKey>(job.Key!["actor-reminder:".Length..]));
            }

            var replacement = new ReminderPayload("replacement");
            var reminder    = await reminders.ScheduleAsync(target, replacement, TimeSpan.FromHours(2), "c");
            await using (var snapshotScope = root.CreateAsyncScope()) {
                var database = snapshotScope.ServiceProvider.GetRequiredService<TestDbContext>();
                var job      = await database.Jobs.AsNoTracking().SingleAsync(row => row.Uid == original);
                var pending  = await database.Executions.AsNoTracking().SingleAsync(row => row.Job == job.CanonicalName && row.State == ExecutionState.Pending);
                Assert.Equal(job.NextRunTime, pending.StartTime);
                Assert.Equal(job.ScheduleVersion, pending.ScheduleVersion);
                Assert.Equal(replacement, JsonSerializer.Deserialize<ReminderPayload>(pending.Variables!["payloadJson"]!, SchemataJson.Default));
                Assert.Contains(await database.Executions.AsNoTracking().ToListAsync(), row => row.Job == job.CanonicalName && row.State == ExecutionState.Cancelled);
            }
            await reminders.CancelAsync(reminder);

            await using var verifyScope = root.CreateAsyncScope();
            var verify    = verifyScope.ServiceProvider.GetRequiredService<TestDbContext>();
            var persisted = await verify.Jobs.AsNoTracking().ToListAsync();
            Assert.Equal(2, persisted.Count);
            var updated = Assert.Single(persisted, job => job.Uid == original);
            Assert.Equal(originalName, updated.Name);
            Assert.Equal(JobState.Paused, updated.State);
            Assert.Equal(replacement, JsonSerializer.Deserialize<ReminderPayload>(updated.Variables!["payloadJson"]!, SchemataJson.Default));
            var other = Assert.Single(persisted, job => job.Uid != original);
            Assert.Equal(JobState.Active, other.State);
            var executions = await verify.Executions.AsNoTracking().ToListAsync();
            Assert.DoesNotContain(executions, execution => execution.Job == updated.CanonicalName
                                                       && execution.State == ExecutionState.Pending);
            Assert.Contains(executions, execution => execution.Job == other.CanonicalName
                                                  && execution.State == ExecutionState.Pending);
        } finally {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Cancel_A_Fired_Reminder_Transitions_Completed_To_Paused_Idempotently_Without_Mutating_Execution() {
        using var connection = OpenDatabase();
        await using var root = await BuildHostAsync(connection);
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(CancellationToken.None);
        var target = new ActorId("recorder", "terminal");
        try {
            var reminders = root.GetRequiredService<IActorReminders>();
            var reminder  = await reminders.ScheduleAsync(target, new ReminderPayload("fire"), TimeSpan.Zero, "welcome");
            await root.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>().DispatchPendingAsync(CancellationToken.None);

            Guid completedVersion;
            Guid executionUid;
            await using (var scope = root.CreateAsyncScope()) {
                var db  = scope.ServiceProvider.GetRequiredService<TestDbContext>();
                var job = await db.Jobs.AsNoTracking().SingleAsync();
                Assert.Equal(JobState.Completed, job.State);
                completedVersion = job.ScheduleVersion;
                var execution = await db.Executions.AsNoTracking().SingleAsync();
                Assert.Equal(ExecutionState.Succeeded, execution.State);
                executionUid = execution.Uid;
            }

            await reminders.CancelAsync(reminder);
            Guid pausedVersion;
            await using (var scope = root.CreateAsyncScope()) {
                var db  = scope.ServiceProvider.GetRequiredService<TestDbContext>();
                var job = await db.Jobs.AsNoTracking().SingleAsync();
                Assert.Equal(JobState.Paused, job.State);
                Assert.NotEqual(completedVersion, job.ScheduleVersion);
                pausedVersion = job.ScheduleVersion;
                var execution = await db.Executions.AsNoTracking().SingleAsync(row => row.Uid == executionUid);
                Assert.Equal(ExecutionState.Succeeded, execution.State);
            }

            // Repeated revocation of a Paused registration is idempotent.
            await reminders.CancelAsync(reminder);
            await using (var scope = root.CreateAsyncScope()) {
                var job = await scope.ServiceProvider.GetRequiredService<TestDbContext>().Jobs.AsNoTracking().SingleAsync();
                Assert.Equal(JobState.Paused, job.State);
                Assert.Equal(pausedVersion, job.ScheduleVersion);
            }

            await reminders.ScheduleAsync(target, new ReminderPayload("replace"), TimeSpan.FromHours(1), "welcome");
            await using var replaced = root.CreateAsyncScope();
            var current = await replaced.ServiceProvider.GetRequiredService<TestDbContext>().Jobs.AsNoTracking().SingleAsync();
            Assert.Equal(JobState.Active, current.State);
            Assert.NotEqual(pausedVersion, current.ScheduleVersion);
        } finally {
            await scheduler.StopAsync(CancellationToken.None);
            await using var cleanup = root.CreateAsyncScope();
            await cleanup.ServiceProvider.GetRequiredService<IActorSystem>().StopAsync(target);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Skip_A_Replaced_Reminder_While_The_Mailbox_Is_Full(bool replace) {
        using var connection = OpenDatabase();
        var state     = new GatedActorState();
        var admitting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var root = await BuildHostAsync(
            connection,
            mailboxCapacity: 1,
            configureActors: builder => builder.Register<GatedReminderActor>("gated", state));
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(CancellationToken.None);

        var target = new ActorId("gated", replace ? "full-replace" : "full-cancel");
        await using var caller = root.CreateAsyncScope();
        var invocation = caller.ServiceProvider;
        try {
            var system = invocation.GetRequiredService<IActorSystem>();
            var actor  = await system.GetAsync(target);

            // 1. Block the active turn on a deterministic gate and fill the 1-slot bounded mailbox.
            var holdTask = actor.AskAsync<HoldTurn, bool>(invocation, new(), timeout: TimeSpan.FromSeconds(30)).AsTask();
            await state.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await actor.TellAsync(invocation, new UnregisteredFiller()); // Ordinary Tell requires no reminder key.

            // 2. Schedule the old reminder and capture its persisted Active row.
            ActorReminder oldHandle;
            SchemataJob   oldJob;
            await using (var scope = root.CreateAsyncScope()) {
                oldHandle = await scope.ServiceProvider.GetRequiredService<IActorReminders>()
                    .ScheduleAsync(target, new ReminderPayload("old"), TimeSpan.Zero, "slot");
                oldJob = await scope.ServiceProvider.GetRequiredService<TestDbContext>().Jobs.AsNoTracking().SingleAsync();
            }

            // 3. Fire the old reminder through ActorReminderJob on a background task; it passes
            //    preflight and blocks in WaitToWriteAsync outside the slot lock.
            var oldFiring = Task.Run(async () => {
                await using var jobScope = root.CreateAsyncScope();
                var innerSystem = jobScope.ServiceProvider.GetRequiredService<IActorSystem>();
                var wrapped     = new AdmittingSignalActorSystem(innerSystem, admitting);
                var job = new ActorReminderJob<SchemataJob>(
                    wrapped,
                    jobScope.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>(),
                    jobScope.ServiceProvider.GetRequiredService<ActorReminderMessageRegistry>());
                var ctx = new JobContext {
                    Job       = oldJob.CanonicalName,
                    Variables = oldJob.Variables!,
                    Execution = new() { Uid = Guid.NewGuid(), ScheduleVersion = oldJob.ScheduleVersion },
                };
                await job.ExecuteAsync(ctx, new AdviceContext(jobScope.ServiceProvider), CancellationToken.None);
            });

            await admitting.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(oldFiring.IsCompleted);

            // 4. Replace or cancel the slot while the old firing waits for mailbox capacity.
            await using (var mutateScope = root.CreateAsyncScope()) {
                var reminders = mutateScope.ServiceProvider.GetRequiredService<IActorReminders>();
                if (replace) {
                    await reminders.ScheduleAsync(target, new ReminderPayload("new"), TimeSpan.Zero, "slot");
                } else {
                    await reminders.CancelAsync(oldHandle);
                }
            }

            // 5. Release the blocked turn and let the old firing drain; it must drop "old".
            state.Release.SetResult();
            await holdTask;
            await oldFiring.WaitAsync(TimeSpan.FromSeconds(30));

            if (replace) {
                await root.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
                    .DispatchPendingAsync(CancellationToken.None);
            }

            // Ask barrier guarantees all previously enqueued items have completed their turns.
            var received = await actor.AskAsync<ReadPayloads, ReminderPayload[]>(invocation, new(), timeout: TimeSpan.FromSeconds(30));
            Assert.DoesNotContain(new ReminderPayload("old"), received);
            if (replace) {
                Assert.Equal([new ReminderPayload("new")], received);
            } else {
                Assert.Empty(received);
            }
            Assert.Equal(0, root.GetRequiredService<ActorReminderSlotLock>().ActiveSlotCount);
        } finally {
            state.Release.TrySetResult();
            await scheduler.StopAsync(CancellationToken.None);
            await invocation.GetRequiredService<IActorSystem>().StopAsync(target);
        }
    }

    [Fact]
    public async Task OneTime_Reminder_Settled_To_Completed_Delivers_When_Valid_And_Discards_When_Canceled_Before_Turn() {
        using var connection = OpenDatabase();
        var state = new GatedActorState();

        await using var root = await BuildHostAsync(
            connection,
            mailboxCapacity: 4,
            configureActors: builder => builder.Register<GatedReminderActor>("gated", state));
        var scheduler  = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = root.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(CancellationToken.None);

        var target = new ActorId("gated", "completed-race");
        await using var caller = root.CreateAsyncScope();
        var invocation = caller.ServiceProvider;
        try {
            var actor  = await invocation.GetRequiredService<IActorSystem>().GetAsync(target);

            // Case 1: One-time reminder enqueues and settles to Completed before the turn starts -> still delivers.
            var hold1 = actor.AskAsync<HoldTurn, bool>(invocation, new(), timeout: TimeSpan.FromSeconds(30)).AsTask();
            await state.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await using (var scope = root.CreateAsyncScope()) {
                await scope.ServiceProvider.GetRequiredService<IActorReminders>()
                    .ScheduleAsync(target, new ReminderPayload("still-valid"), TimeSpan.Zero, "r-valid");
            }
            await dispatcher.DispatchPendingAsync(CancellationToken.None);
            await using (var check = root.CreateAsyncScope()) {
                var job = await check.ServiceProvider.GetRequiredService<TestDbContext>().Jobs.AsNoTracking().SingleAsync();
                Assert.Equal(JobState.Completed, job.State);
            }

            state.Release.SetResult();
            await hold1;
            var afterValid = await actor.AskAsync<ReadPayloads, ReminderPayload[]>(invocation, new(), timeout: TimeSpan.FromSeconds(30));
            Assert.Equal([new ReminderPayload("still-valid")], afterValid);

            // Case 2: One-time reminder settles to Completed, then is explicitly canceled before turn starts -> discarded.
            state.Reset();
            var hold2 = actor.AskAsync<HoldTurn, bool>(invocation, new(), timeout: TimeSpan.FromSeconds(30)).AsTask();
            await state.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

            ActorReminder canceledHandle;
            await using (var scope = root.CreateAsyncScope()) {
                canceledHandle = await scope.ServiceProvider.GetRequiredService<IActorReminders>()
                    .ScheduleAsync(target, new ReminderPayload("canceled-after-complete"), TimeSpan.Zero, "r-canceled");
            }
            await dispatcher.DispatchPendingAsync(CancellationToken.None);
            await using (var cancelScope = root.CreateAsyncScope()) {
                await cancelScope.ServiceProvider.GetRequiredService<IActorReminders>().CancelAsync(canceledHandle);
            }

            state.Release.SetResult();
            await hold2;
            var afterCanceled = await actor.AskAsync<ReadPayloads, ReminderPayload[]>(invocation, new(), timeout: TimeSpan.FromSeconds(30));
            Assert.Equal([new ReminderPayload("still-valid")], afterCanceled);
        } finally {
            state.Release.TrySetResult();
            await scheduler.StopAsync(CancellationToken.None);
            await invocation.GetRequiredService<IActorSystem>().StopAsync(target);
        }
    }

    [Fact]
    public async Task Recurring_Reminder_Fires_Twice_In_Separate_Fresh_Scopes_Including_Zero_Delay() {
        using var connection = OpenDatabase();
        var clock = new MutableClock(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var state = new GatedActorState();

        await using var root = await BuildHostAsync(
            connection,
            time: clock,
            configureActors: builder => builder.Register<GatedReminderActor>("gated", state),
            configureServices: services => services.AddScoped<TurnScopeToken>());
        var scheduler  = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = root.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(CancellationToken.None);

        var target = new ActorId("gated", "periodic");
        await using var caller = root.CreateAsyncScope();
        var invocation = caller.ServiceProvider;
        try {
            var actor  = await invocation.GetRequiredService<IActorSystem>().GetAsync(target);
            var anchor = clock.GetUtcNow().UtcDateTime;

            await using (var scope = root.CreateAsyncScope()) {
                await scope.ServiceProvider.GetRequiredService<IActorReminders>()
                    .ScheduleAsync(target, new ReminderPayload("tick"), TimeSpan.Zero, "heartbeat", TimeSpan.FromMinutes(5));
            }

            await using (var check = root.CreateAsyncScope()) {
                var job = await check.ServiceProvider.GetRequiredService<TestDbContext>().Jobs.AsNoTracking().SingleAsync();
                Assert.Equal(ScheduleType.Periodic, job.ScheduleType);
                Assert.Equal(anchor, job.NextRunTime);
                Assert.Equal(anchor, job.AnchorTime);
            }

            // 1st firing at delay=0.
            await dispatcher.DispatchPendingAsync(CancellationToken.None);
            var first = await actor.AskAsync<ReadPayloads, ReminderPayload[]>(invocation, new(), timeout: TimeSpan.FromSeconds(30));
            Assert.Single(first);

            // 2nd firing after advancing by period.
            clock.Advance(TimeSpan.FromMinutes(5));
            await dispatcher.DispatchPendingAsync(CancellationToken.None);
            var second = await actor.AskAsync<ReadPayloads, ReminderPayload[]>(invocation, new(), timeout: TimeSpan.FromSeconds(30));
            Assert.Equal(2, second.Length);
            Assert.Equal(2, state.ObservedScopeIds.Distinct().Count());
        } finally {
            await scheduler.StopAsync(CancellationToken.None);
            await invocation.GetRequiredService<IActorSystem>().StopAsync(target);
        }
    }

    [Fact]
    public async Task Isolate_Same_Reminder_Name_Across_Addresses_And_Wake_After_Retirement() {
        using var connection = OpenDatabase();
        await using var root = await BuildHostAsync(connection);
        var scheduler  = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = root.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(CancellationToken.None);

        var first  = new ActorId("recorder", "addr-1");
        var second = new ActorId("recorder", "addr-2");
        await using var caller = root.CreateAsyncScope();
        var invocation = caller.ServiceProvider;
        try {
            var system = invocation.GetRequiredService<IActorSystem>();

            await using (var scope = root.CreateAsyncScope()) {
                var reminders = scope.ServiceProvider.GetRequiredService<IActorReminders>();
                var h1 = await reminders.ScheduleAsync(first, new ReminderPayload("one"), TimeSpan.Zero, "shared");
                await reminders.ScheduleAsync(second, new ReminderPayload("two"), TimeSpan.Zero, "shared");
                await reminders.CancelAsync(h1);
            }

            // Activate and retire addr-2 before dispatch to prove waking after retirement.
            var actor2 = await system.GetAsync(second);
            Assert.Null(await actor2.AskAsync<GetReceived, ReminderPayload?>(invocation, new()));
            await system.StopAsync(second);

            await dispatcher.DispatchPendingAsync(CancellationToken.None);

            var actor1 = await system.GetAsync(first);
            Assert.Null(await actor1.AskAsync<GetReceived, ReminderPayload?>(invocation, new()));
            Assert.Equal(new ReminderPayload("two"), await actor2.AskAsync<GetReceived, ReminderPayload?>(invocation, new()));
        } finally {
            await scheduler.StopAsync(CancellationToken.None);
            var actors = invocation.GetRequiredService<IActorSystem>();
            await Task.WhenAll(actors.StopAsync(first), actors.StopAsync(second));
        }
    }

    [Fact]
    public async Task Reject_Bad_Message_Keys_Conflicting_Registrations_And_Invalid_Intervals() {
        // Bidirectional conflict checks fail fast on registration.
        var conflictingKey = new ServiceCollection();
        conflictingKey.AddActorReminderMessage<ReminderPayload>("dup.key");
        Assert.Throws<InvalidOperationException>(() => conflictingKey.AddActorReminderMessage<OtherPayload>("dup.key"));

        var conflictingType = new ServiceCollection();
        conflictingType.AddActorReminderMessage<ReminderPayload>("key.one");
        Assert.Throws<InvalidOperationException>(() => conflictingType.AddActorReminderMessage<ReminderPayload>("key.two"));

        using var connection = OpenDatabase();
        await using var root = await BuildHostAsync(connection);
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(CancellationToken.None);

        try {
            var target = new ActorId("recorder", "bad-key");
            await using var scope = root.CreateAsyncScope();
            var reminders = scope.ServiceProvider.GetRequiredService<IActorReminders>();

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                reminders.ScheduleAsync(target, new ReminderPayload("neg"), TimeSpan.FromSeconds(-1), "bad"));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                reminders.ScheduleAsync(target, new ReminderPayload("zero-period"), TimeSpan.Zero, "bad", TimeSpan.Zero));
            await Assert.ThrowsAsync<FailedPreconditionException>(() =>
                reminders.ScheduleAsync(target, new OtherPayload("unregistered"), TimeSpan.Zero, "bad"));

            // Firing an Active row with an unknown payloadKey fails execution (distinct from stale skip).
            await reminders.ScheduleAsync(target, new ReminderPayload("ok"), TimeSpan.FromHours(1), "corrupt");
            var db  = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var row = await db.Jobs.AsNoTracking().SingleAsync();
            var job = scope.ServiceProvider.GetRequiredService<ActorReminderJob<SchemataJob>>();

            var unknownKeyVars = new Dictionary<string, string?>(row.Variables!) { ["payloadKey"] = "unknown.key" };
            await Assert.ThrowsAsync<FailedPreconditionException>(() => job.ExecuteAsync(new() {
                Job       = row.CanonicalName,
                Variables = unknownKeyVars,
                Execution = new() { Uid = Guid.NewGuid(), ScheduleVersion = row.ScheduleVersion },
            }, new AdviceContext(scope.ServiceProvider), CancellationToken.None));

            var badJsonVars = new Dictionary<string, string?>(row.Variables!) { ["payloadJson"] = "{not-json" };
            await Assert.ThrowsAsync<FailedPreconditionException>(() => job.ExecuteAsync(new() {
                Job       = row.CanonicalName,
                Variables = badJsonVars,
                Execution = new() { Uid = Guid.NewGuid(), ScheduleVersion = row.ScheduleVersion },
            }, new AdviceContext(scope.ServiceProvider), CancellationToken.None));
        } finally {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Reject_Reminder_Without_Consumer_Name_Advisor() {
        using var connection = OpenDatabase();
        await using var root = await BuildHostAsync(connection, nameAdvisors: false);
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(CancellationToken.None);
        try {
            var reminders = root.GetRequiredService<IActorReminders>();
            await Assert.ThrowsAsync<ValidationException>(() => reminders.ScheduleAsync(
                new("recorder", "unnamed"), new ReminderPayload("missing"), TimeSpan.FromHours(1), "welcome"));
            await using var scope = root.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Empty(await database.Jobs.ToListAsync());
            Assert.Empty(await database.Executions.ToListAsync());
        } finally {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Rejected_Reminder_Write_Does_Not_Return_A_Handle_Or_Replace_The_Timer() {
        using var connection = OpenDatabase();
        var veto = new ReminderWriteVeto();
        await using var root = await BuildHostAsync(connection, veto: veto);
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(default);
        var reminders = root.GetRequiredService<IActorReminders>();
        var actor     = new ActorId("recorder", "veto");
        try {
            veto.Enabled = true;
            await Assert.ThrowsAsync<FailedPreconditionException>(() => reminders.ScheduleAsync(
                actor, new ReminderPayload("rejected"), TimeSpan.FromHours(1), "welcome"));

            veto.Enabled = false;
            var original = await reminders.ScheduleAsync(actor, new ReminderPayload("original"), TimeSpan.FromHours(1), "welcome");
            veto.Enabled = true;
            await Assert.ThrowsAsync<FailedPreconditionException>(() => reminders.ScheduleAsync(
                actor, new ReminderPayload("replacement"), TimeSpan.FromHours(2), "welcome"));
            await Assert.ThrowsAsync<FailedPreconditionException>(() => reminders.CancelAsync(original));

            await using var scope = root.CreateAsyncScope();
            var database  = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            var job       = Assert.Single(await database.Jobs.AsNoTracking().ToListAsync());
            var execution = Assert.Single(await database.Executions.AsNoTracking().ToListAsync());
            Assert.Equal(JobState.Active, job.State);
            Assert.Equal(ExecutionState.Pending, execution.State);
            Assert.Equal(new ReminderPayload("original"),
                JsonSerializer.Deserialize<ReminderPayload>(execution.Variables!["payloadJson"]!, SchemataJson.Default));
        } finally {
            await scheduler.StopAsync(default);
        }
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Bridge_Without_A_Scheduler_Rejects_Schedule_And_Cancel() {
        var services = new ServiceCollection();
        new SchemataActorSchedulingFeature<SchemataJob, SchemataJobExecution>().ConfigureServices(
            services, new(), new(), new ConfigurationBuilder().Build(), null!);
        await using var root  = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var reminders = scope.ServiceProvider.GetRequiredService<IActorReminders>();
        var actor     = new ActorId("recorder", "missing-scheduler");

        await Assert.ThrowsAsync<FailedPreconditionException>(() =>
            reminders.ScheduleAsync(actor, new ReminderPayload("never"), TimeSpan.Zero, "reminder"));
        await Assert.ThrowsAsync<FailedPreconditionException>(() => reminders.CancelAsync(new(actor, "reminder")));
    }

    [Fact]
    public async Task Scheduled_Observer_Can_Cancel_The_Same_Reminder() {
        using var connection = OpenDatabase();
        var target = new ActorId("recorder", "reentrant-cancel");
        var observer = new ReminderObserver();
        await using var root = await BuildHostAsync(connection,
            configureServices: services => services.AddSingleton<IJobLifecycleObserver>(observer));
        observer.Scheduled = async ct => {
            await using var scope = root.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IActorReminders>().CancelAsync(new(target, "welcome"), ct);
        };
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(default);
        try {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var scope = root.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IActorReminders>().ScheduleAsync(
                target, new ReminderPayload("original"), TimeSpan.FromHours(1), "welcome", ct: deadline.Token);
            await using var read = root.CreateAsyncScope();
            var db = read.ServiceProvider.GetRequiredService<TestDbContext>();
            Assert.Equal(JobState.Paused, (await db.Jobs.AsNoTracking().SingleAsync()).State);
            Assert.Equal(ExecutionState.Cancelled, (await db.Executions.AsNoTracking().SingleAsync()).State);
        } finally {
            await scheduler.StopAsync(default);
        }
    }

    [Fact]
    public async Task Unscheduled_Observer_Can_Rearm_The_Slot_And_The_Old_Queued_Turn_Is_Dropped() {
        using var connection = OpenDatabase();
        var clock = new MutableClock(new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
        var state = new GatedActorState();
        var observer = new ReminderObserver();
        await using var root = await BuildHostAsync(connection, time: clock,
            configureActors: builder => builder.Register<GatedReminderActor>("gated", state),
            configureServices: services => services.AddSingleton<IJobLifecycleObserver>(observer));
        var scheduler = root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = root.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        await scheduler.StartAsync(default);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var target = new ActorId("gated", "reentrant-rearm");
        observer.Unscheduled = async ct => {
            await using var scope = root.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IActorReminders>().ScheduleAsync(
                target, new ReminderPayload("replacement"), TimeSpan.FromHours(2), "welcome", ct: ct);
        };
        await using var caller = root.CreateAsyncScope();
        var invocation = caller.ServiceProvider;
        try {
            var actor = await invocation.GetRequiredService<IActorSystem>().GetAsync(target);
            var hold = actor.AskAsync<HoldTurn, bool>(invocation, new(), timeout: TimeSpan.FromSeconds(5)).AsTask();
            await state.Entered.Task.WaitAsync(deadline.Token);
            await using var write = root.CreateAsyncScope();
            var reminders = write.ServiceProvider.GetRequiredService<IActorReminders>();
            var reminder = await reminders.ScheduleAsync(target, new ReminderPayload("original"), TimeSpan.Zero,
                "welcome", TimeSpan.FromHours(1), deadline.Token);
            await dispatcher.DispatchPendingAsync(deadline.Token);

            await using var read = root.CreateAsyncScope();
            var db = read.ServiceProvider.GetRequiredService<TestDbContext>();
            var original = await db.Jobs.AsNoTracking().SingleAsync(deadline.Token);
            Assert.Single(await db.Executions.AsNoTracking().Where(row => row.State == ExecutionState.Succeeded).ToListAsync(deadline.Token));
            await using (var cancel = root.CreateAsyncScope()) {
                await cancel.ServiceProvider.GetRequiredService<IActorReminders>().CancelAsync(reminder, deadline.Token);
            }
            var replacement = await db.Jobs.AsNoTracking().SingleAsync(deadline.Token);
            Assert.Equal(JobState.Active, replacement.State);
            Assert.Equal(original.Uid, replacement.Uid);
            Assert.NotEqual(original.ScheduleVersion, replacement.ScheduleVersion);
            var pending = await db.Executions.AsNoTracking().SingleAsync(row => row.State == ExecutionState.Pending, deadline.Token);
            Assert.Equal(replacement.ScheduleVersion, pending.ScheduleVersion);

            state.Release.TrySetResult();
            await hold;
            Assert.Empty(await actor.AskAsync<ReadPayloads, ReminderPayload[]>(invocation, new(), timeout: TimeSpan.FromSeconds(5)));
            clock.Advance(TimeSpan.FromHours(2));
            await dispatcher.DispatchPendingAsync(deadline.Token);
            Assert.Equal([new ReminderPayload("replacement")],
                await actor.AskAsync<ReadPayloads, ReminderPayload[]>(invocation, new(), timeout: TimeSpan.FromSeconds(5)));
        } finally {
            state.Release.TrySetResult();
            await scheduler.StopAsync(default);
            await invocation.GetRequiredService<IActorSystem>().StopAsync(target);
        }
    }

    private sealed class ReminderObserver : IJobLifecycleObserver
    {
        public Func<CancellationToken, Task>? Scheduled { get; set; }
        public Func<CancellationToken, Task>? Unscheduled { get; set; }

        public Task OnScheduledAsync(SchemataJob job, CancellationToken ct) => Scheduled?.Invoke(ct) ?? Task.CompletedTask;
        public Task OnUnscheduledAsync(SchemataJob job, CancellationToken ct) => Unscheduled?.Invoke(ct) ?? Task.CompletedTask;
        public Task OnTriggeredAsync(SchemataJob job, JobContext context, CancellationToken ct) => Task.CompletedTask;
        public Task OnSucceededAsync(SchemataJob job, JobContext context, CancellationToken ct) => Task.CompletedTask;
        public Task OnFailedAsync(SchemataJob job, JobContext context, Exception exception, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed record HoldTurn : IRequest<bool>;
    private sealed record ReadPayloads : IRequest<ReminderPayload[]>;
    private sealed record UnregisteredFiller : IMessage;
    private sealed record OtherPayload(string Text) : IMessage;

    private sealed class TurnScopeToken
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    private sealed class GatedActorState
    {
        public TaskCompletionSource  Entered          { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource  Release          { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<ReminderPayload> Received         { get; }              = [];
        public List<Guid>            ObservedScopeIds { get; }              = [];

        public void Reset() {
            Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed class GatedReminderActor(GatedActorState state) : IActor
    {
        public ValueTask OnStartedAsync(IActorContext context) => ValueTask.CompletedTask;
        public ValueTask OnStoppedAsync(IActorContext context) => ValueTask.CompletedTask;
        public ValueTask<bool> OnFailedAsync(IActorContext context, Exception error) => ValueTask.FromResult(false);

        public async ValueTask OnReceiveAsync(IActorContext context, Envelope envelope) {
            switch (envelope.Payload) {
                case HoldTurn:
                    state.Entered.TrySetResult();
                    await state.Release.Task;
                    await context.ReplyAsync(true);
                    break;
                case ReadPayloads:
                    await context.ReplyAsync(state.Received.ToArray());
                    break;
                case ReminderPayload payload:
                    state.Received.Add(payload);
                    if (context.Services.GetService<TurnScopeToken>() is { } scopeToken) {
                        state.ObservedScopeIds.Add(scopeToken.Id);
                    }
                    break;
            }
        }
    }

    private sealed class AdmittingSignalActorSystem(IActorSystem inner, TaskCompletionSource admitting) : IActorSystem
    {
        public Task<IActorRef> SpawnAsync(ActorId id, Props props) => inner.SpawnAsync(id, props);
        public async Task<IActorRef> GetAsync(ActorId id) => new AdmittingSignalActorRef(await inner.GetAsync(id), admitting);
        public Task StopAsync(ActorId id) => inner.StopAsync(id);
    }

    private sealed class AdmittingSignalActorRef(IActorRef inner, TaskCompletionSource admitting) : IActorRef
    {
        public ActorId Id => inner.Id;

        public ValueTask TellAsync<T>(IServiceProvider services, T message, MessageContext? context = null, CancellationToken ct = default)
            where T : IMessage => inner.TellAsync(services, message, context, ct);

        public ValueTask<bool> TellReminderAsync(
            IServiceProvider services, IMessage message, MessageContext messageContext,
            ActorReminderFire fire, CancellationToken ct = default
        ) {
            admitting.TrySetResult();
            return inner.TellReminderAsync(services, message, messageContext, fire, ct);
        }

        public ValueTask<TResponse> AskAsync<TRequest, TResponse>(
            IServiceProvider services, TRequest request, MessageContext? context = null,
            TimeSpan? timeout = null, CancellationToken ct = default
        ) where TRequest : IRequest<TResponse> => inner.AskAsync<TRequest, TResponse>(services, request, context, timeout, ct);
    }

    private sealed class ObservedClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly TaskCompletionSource<TimeSpan> _firstTimer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TimeSpan> FirstTimer => _firstTimer.Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _firstTimer.TrySetResult(dueTime);
            return timer;
        }
    }

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class ReminderWriteVeto : IRepositoryAddAdvisor<SchemataJob>, IRepositoryUpdateAdvisor<SchemataJob>
    {
        internal bool Enabled { get; set; }
        public int Order => 50_000_000;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataJob> repository,
            SchemataJob entity, MutationOptions options, CancellationToken ct) =>
            Task.FromResult(Enabled ? AdviseResult.Handle : AdviseResult.Continue);
    }

    private static SqliteConnection OpenDatabase() {
        var connection = new SqliteConnection($"Data Source=reminders-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
        connection.Open();
        return connection;
    }

    private static async Task<ServiceProvider> BuildHostAsync(
        SqliteConnection            connection,
        bool                        nameAdvisors      = true,
        ReminderWriteVeto?          veto              = null,
        int?                        mailboxCapacity   = null,
        TimeProvider?               time              = null,
        Action<SchemataActorBuilder>? configureActors = null,
        Action<IServiceCollection>? configureServices = null
    ) {
        var services = new ServiceCollection();
        if (time is not null) {
            services.AddSingleton(time);
        }

        services.AddDbContextFactory<TestDbContext>(options => options
                     .UseSqlite(connection.ConnectionString)
                     .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataJob, EfCoreRepository<TestDbContext, SchemataJob>>();
        services.AddRepository<SchemataJobExecution, EfCoreRepository<TestDbContext, SchemataJobExecution>>();
        var registry = new ResourceRegistry();
        registry.Add(new(typeof(SchemataJob)), []);
        registry.Add(new(typeof(SchemataJobExecution)), []);
        services.TryAddSingleton(registry);
        services.TryAddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        if (nameAdvisors) {
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJob>, SchedulingNameAdvisor<SchemataJob>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, SchedulingNameAdvisor<SchemataJobExecution>>());
        }
        if (veto is not null) {
            services.AddSingleton<IRepositoryAddAdvisor<SchemataJob>>(veto);
            services.AddSingleton<IRepositoryUpdateAdvisor<SchemataJob>>(veto);
        }
        services.AddSchemataScheduling();
        services.AddSchemataSchedulingRepositoryStore();
        var actorBuilder = new SchemataActorBuilder(new(), services);
        actorBuilder.Register<RecordingActor>("recorder");
        configureActors?.Invoke(actorBuilder);
        services.AddSchemataActor();
        if (mailboxCapacity is { } capacity) {
            services.Configure<SchemataActorOptions>(o => o.MailboxCapacity = capacity);
        }

        new SchemataActorSchedulingFeature<SchemataJob, SchemataJobExecution>().ConfigureServices(
            services, new(), new(), new ConfigurationBuilder().Build(), null!);
        services.AddActorReminderMessage<ReminderPayload>("tests.reminder.payload");
        configureServices?.Invoke(services);

        var root = services.BuildServiceProvider();
        await using (var scope = root.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync();
        }
        var jobRegistry = root.GetRequiredService<IScheduledJobRegistry>();
        var options     = root.GetRequiredService<IOptions<SchemataSchedulingOptions>>();
        jobRegistry.RegisterAll(options.Value.Jobs.Select(job => job.JobType));
        return root;
    }
}
