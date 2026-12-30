using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Core;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation.Entities;
using Schemata.Flow.Bpmn;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Scheduling.Features;
using Schemata.Flow.Scheduling.Integration.Tests.Fixtures;
using Schemata.Flow.Scheduling.Runtime;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Features;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Flow.Scheduling.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class FlowTimerBridgeShould : IClassFixture<TimerBridgeFixture>
{
    private readonly TimerBridgeFixture _fixture;

    public FlowTimerBridgeShould(TimerBridgeFixture fixture) { _fixture = fixture; }

    [Theory]
    [InlineData(typeof(ParallelTimerProcess))]
    [InlineData(typeof(ReversedParallelTimerProcess))]
    public async Task Same_Name_Parallel_Timers_Move_Only_Their_Bound_Token(Type graph) {
        var name = await RegisterAsync(graph);
        var process = await StartAsync(name);
        var processName = Assert.IsType<string>(process.CanonicalName);
        var waiting = await ReadTokensAsync(processName);
        Assert.Equal(2, waiting.Count);
        var a = Assert.Single(waiting, token => token.WaitingAtName == "timer-a");
        var b = Assert.Single(waiting, token => token.WaitingAtName == "timer-b");
        var jobs = await ReadJobsAsync(processName);
        Assert.Equal(2, jobs.Count);
        var jobA = Assert.Single(jobs, job => job.Variables!["tokenName"] == a.CanonicalName);
        var jobB = Assert.Single(jobs, job => job.Variables!["tokenName"] == b.CanonicalName);
        var firingA = await ReadPendingExecutionAsync(jobA.CanonicalName!);
        var firingB = await ReadPendingExecutionAsync(jobB.CanonicalName!);
        Assert.NotNull(firingA);
        Assert.NotNull(firingB);

        using (var scope = _fixture.CreateScope()) {
            await scope.ServiceProvider.GetRequiredService<IProcessRegistry>()
                .RegisterAsync<ReentrantGatewayTimerProcess>(FlowConstants.Engines.Bpmn, c => {
                    c.Name = name; c.Version = "replacement"; c.IsLatest = true;
                });
        }

        await FireExecutionAsync(jobA, firingA);

        var afterFirst = await ReadTokensAsync(processName);
        Assert.Equal(2, afterFirst.Count);
        var fired = Assert.Single(afterFirst, token => token.CanonicalName == a.CanonicalName);
        Assert.Equal(("Active", "task-a", (string?)null), (fired.State, fired.StateName, fired.WaitingAtName));
        var untouched = Assert.Single(afterFirst, token => token.CanonicalName == b.CanonicalName);
        Assert.Equal((b.State, b.StateName, b.WaitingAtName), (untouched.State, untouched.StateName, untouched.WaitingAtName));
        Assert.Equal(firingB.Uid, (await ReadPendingExecutionAsync(jobB.CanonicalName!))?.Uid);
        Assert.Equal(a.CanonicalName, Assert.Single(await ReadTransitionsAsync(processName), t => t.TimerExecutionUid == firingA.Uid).Token);

        await FireExecutionAsync(jobB, firingB);

        var afterBoth = await ReadTokensAsync(processName);
        Assert.Collection(afterBoth.OrderBy(t => t.StateName),
            first => Assert.Equal((a.CanonicalName, "Active", "task-a", (string?)null),
                (first.CanonicalName, first.State, first.StateName, first.WaitingAtName)),
            second => Assert.Equal((b.CanonicalName, "Active", "task-b", (string?)null),
                (second.CanonicalName, second.State, second.StateName, second.WaitingAtName)));
        Assert.Equal(b.CanonicalName, Assert.Single(await ReadTransitionsAsync(processName), t => t.TimerExecutionUid == firingB.Uid).Token);
    }

    [Theory]
    [InlineData(typeof(CompetingTimerProcess))]
    [InlineData(typeof(ReversedCompetingTimerProcess))]
    [InlineData(typeof(IdenticalCompetingTimerProcess))]
    public async Task Same_Name_Gateway_Timers_Consume_The_Bound_Catch_In_Either_Declaration_Order(Type graph) {
        var name = await RegisterAsync(graph);
        foreach (var branch in new[] { "a", "b" }) {
            var process = await StartAsync(name);
            var processName = Assert.IsType<string>(process.CanonicalName);
            var token = await ReadTokenAsync(processName);
            var jobs = await ReadJobsAsync(processName);
            var chosen = Assert.Single(jobs, job => job.Variables!["elementName"] == $"timer-{branch}");
            var sibling = Assert.Single(jobs, job => job.CanonicalName != chosen.CanonicalName);
            var execution = await ReadPendingExecutionAsync(chosen.CanonicalName!);
            Assert.NotNull(execution);
            var previous = await ReadTransitionsAsync(processName);

            await AssertStaleFiringAsync(chosen, Guid.NewGuid());
            Assert.Equal(previous.Select(t => t.Uid).Order(), (await ReadTransitionsAsync(processName)).Select(t => t.Uid).Order());

            await FireExecutionAsync(chosen, execution);

            var moved = await ReadTokenAsync(processName);
            Assert.Equal(token.CanonicalName, moved.CanonicalName);
            Assert.Equal($"task-{branch}", moved.StateName);
            var transition = Assert.Single(await ReadTransitionsAsync(processName), t => t.TimerExecutionUid == execution.Uid);
            Assert.Equal($"task-{branch}", transition.Posterior);
            Assert.Null(await ReadPendingExecutionAsync(sibling.CanonicalName!));
        }
    }

    [Fact]
    public async Task Arm_Catch_Handlers_On_The_Timer_Triggered_Path() {
        var process = await StartAsync(nameof(ParallelTimerProcess));

        var jobs      = await ReadJobsAsync(process.CanonicalName!);
        var job       = jobs[0];
        var tokenName = job.Variables!["tokenName"];

        await FireAsync(job);

        var observed = _fixture.Observed
                               .Where(record => record.Process == process.CanonicalName)
                               .ToList();
        Assert.Contains(observed, record => record.Token == tokenName && record.PreviousWaitingAtName is "timer-a" or "timer-b");
    }

    [Fact]
    public async Task Project_Bound_Source_Write_Back_On_Timer_Trigger() {
        var order   = await CreateOrderAsync();
        var process = await StartWithSourceAsync(nameof(SourceTimerProcess), order);

        var job = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        await FireAsync(job);

        var persisted = await ReadOrderAsync(order.Uid);
        Assert.Equal("apply", persisted.State);
    }

    [Fact]
    public async Task Reentering_The_Gateway_Replaces_The_Timer_And_Rejects_The_Stale_Firing() {
        var definition = await RegisterAsync(typeof(ReentrantGatewayTimerProcess));
        var process    = await StartAsync(definition);

        var token = await ReadTokenAsync(process.CanonicalName!);
        Assert.Equal("gateway", token.WaitingAtName);
        var job = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        Assert.Equal(JobState.Active, job.State);
        var firstVersion   = job.ScheduleVersion;
        var firstExecution = await ReadPendingExecutionAsync(job.CanonicalName!);
        Assert.NotNull(firstExecution);
        Assert.Equal(firstVersion, firstExecution.ScheduleVersion);

        await CorrelateAsync(process, "redo-message");

        // Leaving through the message branch cancelled the pending timer branch; re-entering
        // armed a fresh generation under the same job identity.
        var reentered = await ReadTokenAsync(process.CanonicalName!);
        Assert.Equal("gateway", reentered.WaitingAtName);
        var rearmed = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        Assert.Equal(JobState.Active, rearmed.State);
        Assert.Equal(job.CanonicalName, rearmed.CanonicalName);
        Assert.NotEqual(firstVersion, rearmed.ScheduleVersion);
        var cancelled = await ReadExecutionAsync(firstExecution.Uid);
        Assert.Equal(ExecutionState.Cancelled, cancelled.State);
        var current = await ReadPendingExecutionAsync(rearmed.CanonicalName!);
        Assert.NotNull(current);
        Assert.Equal(rearmed.ScheduleVersion, current.ScheduleVersion);

        var beforeStale = (await ReadTransitionsAsync(process.CanonicalName!)).Select(t => t.Uid).Order().ToArray();
        await AssertStaleFiringAsync(rearmed, firstVersion);
        Assert.Equal("gateway", (await ReadTokenAsync(process.CanonicalName!)).WaitingAtName);
        Assert.Equal(beforeStale, (await ReadTransitionsAsync(process.CanonicalName!)).Select(t => t.Uid).Order());
        Assert.Equal(current.Uid, (await ReadPendingExecutionAsync(rearmed.CanonicalName!))?.Uid);

        await FireExecutionAsync(rearmed, current);

        var completed = await ReadTokenAsync(process.CanonicalName!);
        Assert.Null(completed.WaitingAtName);
        Assert.Equal("end", completed.StateName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gateway_Bridges_Keep_One_Winner_And_Disarm_On_Cancellation(bool embedded) {
        var definition = await RegisterAsync(embedded ? typeof(NestedGatewayTimerProcess) : typeof(ReentrantGatewayTimerProcess));
        var process = await StartAsync(definition);

        var job = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        Assert.Equal("redo-message", Assert.Single(await ReadSubscriptionsAsync(process.CanonicalName!)).EventType);
        var original = await ReadPendingExecutionAsync(job.CanonicalName!);
        Assert.NotNull(original);

        await CorrelateAsync(process, "redo-message");
        var rearmed = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        Assert.Equal(job.Uid, rearmed.Uid);
        Assert.NotEqual(job.ScheduleVersion, rearmed.ScheduleVersion);
        await AssertStaleFiringAsync(rearmed, job.ScheduleVersion);
        var pending = await ReadPendingExecutionAsync(rearmed.CanonicalName!);
        Assert.NotNull(pending);
        await FireExecutionAsync(rearmed, pending);

        Assert.Empty(await ReadSubscriptionsAsync(process.CanonicalName!));
        Assert.DoesNotContain(await ReadTokensAsync(process.CanonicalName!), token => token.WaitingAtName == "gateway");

        var cancelled = await StartAsync(definition);
        var staleTimer = Assert.Single(await ReadJobsAsync(cancelled.CanonicalName!));
        await TerminateAsync(cancelled);
        Assert.Empty(await ReadSubscriptionsAsync(cancelled.CanonicalName!));
        Assert.Null(await ReadPendingExecutionAsync(staleTimer.CanonicalName!));
        await AssertStaleFiringAsync(staleTimer, staleTimer.ScheduleVersion);
    }

    [Fact]
    public async Task Vetoed_Schedule_Write_Rolls_Back_The_Wait_And_Preserves_The_Prior_Timer() {
        var definition = await RegisterAsync(typeof(ReentrantGatewayTimerProcess));
        _fixture.VetoScheduleCreation = true;
        try {
            await Assert.ThrowsAsync<FailedPreconditionException>(() => StartAsync(definition));
        } finally {
            _fixture.VetoScheduleCreation = false;
        }
        using (var scope = _fixture.CreateScope()) {
            var processes = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
            Assert.False(await processes.AnyAsync(query => query.Where(process => process.DefinitionName == definition)));
        }

        var process = await StartAsync(definition);
        var previous = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        var pending = await ReadPendingExecutionAsync(previous.CanonicalName!);
        Assert.NotNull(pending);

        _fixture.VetoScheduleUpdate = true;
        try {
            await Assert.ThrowsAsync<FailedPreconditionException>(() => CorrelateAsync(process, "redo-message"));
            await Assert.ThrowsAsync<FailedPreconditionException>(() => TerminateAsync(process));
        } finally {
            _fixture.VetoScheduleUpdate = false;
        }

        Assert.Equal("gateway", (await ReadTokenAsync(process.CanonicalName!)).WaitingAtName);
        var retained = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        Assert.Equal(previous.ScheduleVersion, retained.ScheduleVersion);
        Assert.Equal(pending.Uid, (await ReadPendingExecutionAsync(previous.CanonicalName!))?.Uid);
        await FireExecutionAsync(retained, pending);
    }

    [Fact]
    public async Task Manual_Run_Cannot_Redirect_A_Current_Timer_To_Another_Process() {
        var definition = await RegisterAsync(typeof(ReentrantGatewayTimerProcess));
        var original = await StartAsync(definition);
        var other = await StartAsync(definition);
        var job = Assert.Single(await ReadJobsAsync(original.CanonicalName!));
        var otherJob = Assert.Single(await ReadJobsAsync(other.CanonicalName!));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var scope = _fixture.CreateScope();
        var services = scope.ServiceProvider;
        var run = new RunJobHandler<SchemataJob, SchemataJobExecution>(
            services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>(), services,
            services.GetRequiredService<IScheduledJobRegistry>());

        var operation = await run.HandleAsync(new() {
            CanonicalName = job.CanonicalName,
            Variables = otherJob.Variables,
        }, new AdviceContext(services), deadline.Token);
        await _fixture.DispatchPendingAsync();
        var result = await services.GetRequiredService<IOperationService>()
            .GetAsync(operation.CanonicalName ?? operation.Name!, deadline.Token);

        Assert.True(result.Done);
        Assert.NotNull(result.Error);
        Assert.Equal("gateway", (await ReadTokenAsync(original.CanonicalName!)).WaitingAtName);
        Assert.Equal("gateway", (await ReadTokenAsync(other.CanonicalName!)).WaitingAtName);

        // Even with the owning process's own variables, manual :run has no scheduled occurrence
        // and cannot construct a Flow timer continuation.
        var sameProcessRun = await run.HandleAsync(new() {
            CanonicalName = job.CanonicalName,
            Variables     = job.Variables,
        }, new AdviceContext(services), deadline.Token);
        await _fixture.DispatchPendingAsync();
        var sameProcessResult = await services.GetRequiredService<IOperationService>()
            .GetAsync(sameProcessRun.CanonicalName ?? sameProcessRun.Name!, deadline.Token);

        Assert.True(sameProcessResult.Done);
        Assert.NotNull(sameProcessResult.Error);
        Assert.Equal("gateway", (await ReadTokenAsync(original.CanonicalName!)).WaitingAtName);
    }

    [Fact]
    public async Task Rearm_After_Admission_Rejects_The_Firing_Inside_The_Flow_Turn() {
        var definition = await RegisterAsync(typeof(ReentrantGatewayTimerProcess));
        var process    = await StartAsync(definition);
        var job        = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        var pending    = await ReadPendingExecutionAsync(job.CanonicalName!);
        Assert.NotNull(pending);
        Assert.NotNull(pending.OccurrenceTime);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        _fixture.BeforeTimerTurn = async (request, ct) => {
            if (request.ProcessCanonicalName != process.CanonicalName) return;
            entered.SetResult();
            await release.Task.WaitAsync(ct);
        };

        using var scope = _fixture.CreateScope();
        var timer = new FlowTimerJob<SchemataJob>();
        var firing = timer.ExecuteAsync(new() {
            Job       = job.CanonicalName,
            Variables = job.Variables!,
            Execution = new() {
                Uid             = pending.Uid,
                OccurrenceTime  = pending.OccurrenceTime,
                ScheduleVersion = job.ScheduleVersion,
            },
        }, new AdviceContext(scope.ServiceProvider), deadline.Token);

        try {
            await entered.Task.WaitAsync(deadline.Token);
            await CorrelateAsync(process, "redo-message").WaitAsync(deadline.Token);
            var rearmed = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
            Assert.NotEqual(job.ScheduleVersion, rearmed.ScheduleVersion);
        } finally {
            _fixture.BeforeTimerTurn = null;
            release.TrySetResult();
        }

        var stale = await Assert.ThrowsAsync<FailedPreconditionException>(() => firing);
        Assert.Equal(FlowResources.FLOW_TIMER_STALE_FIRING, Assert.Single(stale.Details!.OfType<ErrorInfoDetail>()).Reason);
        Assert.Equal("gateway", (await ReadTokenAsync(process.CanonicalName!)).WaitingAtName);
    }

    [Fact]
    public async Task NonInterrupting_Recurring_Boundary_Preserves_Generation_Deduplicates_Replay_And_Advances_Next_Occurrence() {
        var definition = await RegisterAsync(typeof(NonInterruptingRecurringBoundaryProcess));
        var order      = await CreateOrderAsync();
        var process    = await StartWithSourceAsync(definition, order);

        var job = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        Assert.Equal(JobState.Active, job.State);
        var initialVersion = job.ScheduleVersion;
        var firstPending   = await ReadPendingExecutionAsync(job.CanonicalName!);
        Assert.NotNull(firstPending);
        Assert.NotNull(firstPending.OccurrenceTime);
        var firstDue = firstPending.OccurrenceTime.Value;

        // 1. First real dispatcher firing advances the non-interrupting branch, preserves generation,
        //    marks one transition with the occurrence UID, and schedules the next Pending due time.
        await FireExecutionAsync(job, firstPending);

        var afterFirstJob = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        Assert.Equal(JobState.Active, afterFirstJob.State);
        Assert.Equal(initialVersion, afterFirstJob.ScheduleVersion);
        var secondPending = await ReadPendingExecutionAsync(afterFirstJob.CanonicalName!);
        Assert.NotNull(secondPending);
        Assert.NotEqual(firstPending.Uid, secondPending.Uid);
        Assert.Equal(initialVersion, secondPending.ScheduleVersion);
        Assert.NotNull(secondPending.OccurrenceTime);
        Assert.True(secondPending.OccurrenceTime.Value > firstDue);

        var afterFirstOrder       = await ReadOrderAsync(order.Uid);
        Assert.Equal("before|tick", afterFirstOrder.TaskValue);
        var afterFirstTransitions = await ReadTransitionsAsync(process.CanonicalName!);
        var firstMarked           = Assert.Single(afterFirstTransitions, t => t.TimerExecutionUid == firstPending.Uid);
        Assert.DoesNotContain("TimerExecutionUid", JsonSerializer.Serialize(firstMarked), StringComparison.OrdinalIgnoreCase);

        // 2. Replaying the same captured occurrence row through the real dispatcher (simulating a
        //    crash before settlement reclaim) does NOT write another transition or rerun the action.
        using (var replayScope = _fixture.CreateScope()) {
            var executions = replayScope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            var captured   = await executions.FindAsync([firstPending.Uid]);
            Assert.NotNull(captured);
            captured.State           = ExecutionState.Running;
            captured.EndTime         = null;
            captured.SettlementState = null;
            captured.LeaseExpireTime = DateTime.UtcNow.AddSeconds(-5);
            await executions.UpdateAsync(captured);
            await executions.CommitAsync();
        }
        await _fixture.DispatchPendingAsync();

        var afterReplayOrder       = await ReadOrderAsync(order.Uid);
        Assert.Equal("before|tick", afterReplayOrder.TaskValue);
        var afterReplayTransitions = await ReadTransitionsAsync(process.CanonicalName!);
        Assert.Equal(afterFirstTransitions.Count, afterReplayTransitions.Count);
        Assert.Single(afterReplayTransitions, t => t.TimerExecutionUid == firstPending.Uid);
        var afterReplayPending = await ReadPendingExecutionAsync(afterFirstJob.CanonicalName!);
        Assert.NotNull(afterReplayPending);
        Assert.Equal(secondPending.Uid, afterReplayPending.Uid);

        // 3. The second valid occurrence under the same ScheduleVersion advances the process and
        //    writes its own marked transition.
        await FireExecutionAsync(afterFirstJob, secondPending);

        var afterSecondJob = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        Assert.Equal(JobState.Active, afterSecondJob.State);
        Assert.Equal(initialVersion, afterSecondJob.ScheduleVersion);
        var thirdPending = await ReadPendingExecutionAsync(afterSecondJob.CanonicalName!);
        Assert.NotNull(thirdPending);
        Assert.NotEqual(secondPending.Uid, thirdPending.Uid);
        Assert.True(thirdPending.OccurrenceTime!.Value > secondPending.OccurrenceTime.Value);

        var afterSecondOrder       = await ReadOrderAsync(order.Uid);
        Assert.Equal("before|tick|tick", afterSecondOrder.TaskValue);
        var afterSecondTransitions = await ReadTransitionsAsync(process.CanonicalName!);
        Assert.Single(afterSecondTransitions, t => t.TimerExecutionUid == firstPending.Uid);
        Assert.Single(afterSecondTransitions, t => t.TimerExecutionUid == secondPending.Uid);

        // 4. Vetoing the marked transition write (NoWrite) fails the turn and rolls back source writes.
        _fixture.VetoMarkedTransition = true;
        try {
            using var vetoScope = _fixture.CreateScope();
            var       timerJob  = new FlowTimerJob<SchemataJob>();
            await Assert.ThrowsAsync<FailedPreconditionException>(() => timerJob.ExecuteAsync(new() {
                Job       = afterSecondJob.CanonicalName,
                Variables = afterSecondJob.Variables!,
                Execution = new() {
                    Uid             = thirdPending.Uid,
                    OccurrenceTime  = thirdPending.OccurrenceTime,
                    ScheduleVersion = afterSecondJob.ScheduleVersion,
                },
            }, new AdviceContext(vetoScope.ServiceProvider), CancellationToken.None));
        } finally {
            _fixture.VetoMarkedTransition = false;
        }

        Assert.Equal("before|tick|tick", (await ReadOrderAsync(order.Uid)).TaskValue);
        Assert.DoesNotContain(await ReadTransitionsAsync(process.CanonicalName!), t => t.TimerExecutionUid == thirdPending.Uid);

        // 5. Completing the host exits the boundary and rejects any old firing under initialVersion.
        var hostToken = Assert.Single(await ReadTokensAsync(process.CanonicalName!), t => t.State == "Active" && t.StateName == "host");
        await CompleteAsync(process, hostToken.CanonicalName);
        await AssertStaleFiringAsync(afterSecondJob, initialVersion);
    }

    [Fact]
    public async Task Refused_Timer_Settles_Without_Moving_The_Wait_Or_Rearming_Its_Sibling() {
        var name = await RegisterAsync(typeof(GuardedTimerProcess));
        var process = await StartAsync(name);
        var processName = Assert.IsType<string>(process.CanonicalName);
        var waiting = await ReadTokenAsync(processName);
        var before = await ReadTransitionsAsync(processName);
        var jobs = await ReadJobsAsync(processName);
        var refused = Assert.Single(jobs, j => j.Variables!["elementName"] == "refused");
        var sibling = Assert.Single(jobs, j => j.Variables!["elementName"] == "sibling");
        var refusedFiring = await ReadPendingExecutionAsync(refused.CanonicalName!);
        var siblingFiring = await ReadPendingExecutionAsync(sibling.CanonicalName!);
        Assert.NotNull(refusedFiring);
        Assert.NotNull(siblingFiring);

        await FireExecutionAsync(refused, refusedFiring);

        var retained = await ReadTokenAsync(processName);
        Assert.Equal((waiting.Uid, waiting.Timestamp, waiting.WaitingAtName), (retained.Uid, retained.Timestamp, retained.WaitingAtName));
        Assert.Equal(before.Select(t => t.Uid).Order(), (await ReadTransitionsAsync(processName)).Select(t => t.Uid).Order());
        var stillPending = await ReadPendingExecutionAsync(sibling.CanonicalName!);
        Assert.NotNull(stillPending);
        Assert.Equal((siblingFiring.Uid, siblingFiring.ScheduleVersion), (stillPending.Uid, stillPending.ScheduleVersion));

        await FireExecutionAsync(sibling, siblingFiring);

        var moved = Assert.Single(await ReadTransitionsAsync(processName), t => !before.Any(row => row.Uid == t.Uid));
        Assert.Equal((waiting.CanonicalName, "done", siblingFiring.Uid), (moved.Token, moved.Posterior, moved.TimerExecutionUid));
    }

    [Fact]
    public async Task Accepted_Timer_Fails_When_Its_Procedure_Propagates_A_Nested_Guard_Refusal() {
        var nested = new TimerBridgeFixture();
        await nested.InitializeAsync();
        try {
            using var nestedScope = nested.CreateScope();
            await nestedScope.ServiceProvider.GetRequiredService<IProcessRegistry>()
                .RegisterAsync<RefusingMessageProcess>(FlowConstants.Engines.Bpmn);
            var nestedRunner = nestedScope.ServiceProvider.GetRequiredService<FlowRunner>();
            var nestedProcess = await nestedRunner.StartAsync(nameof(RefusingMessageProcess));

            var name = await RegisterAsync(typeof(NestedRefusalTimerProcess));
            using var scope = _fixture.CreateScope();
            var registration = scope.ServiceProvider.GetRequiredService<IProcessRegistry>().GetRegistration(name);
            var definition = Assert.IsType<NestedRefusalTimerProcess>(registration?.Definition);
            FlowTriggerConditionNotMetException? nestedRefusal = null;
            definition.InvokeNestedAsync = async ct => {
                try {
                    await nestedRunner.CorrelateAsync(nestedProcess, "approve", (string?)null, null, null, ct);
                } catch (FlowTriggerConditionNotMetException refusal) {
                    nestedRefusal = refusal;
                    throw;
                }
            };

            var process = await StartAsync(name);
            var processName = Assert.IsType<string>(process.CanonicalName);
            var waiting = await ReadTokenAsync(processName);
            var before = await ReadTransitionsAsync(processName);
            var job = Assert.Single(await ReadJobsAsync(processName));
            var firing = await ReadPendingExecutionAsync(job.CanonicalName!);
            Assert.NotNull(firing);

            await FireExecutionAsync(job, firing, ExecutionState.Failed);

            Assert.NotNull(nestedRefusal);
            var retained = await ReadTokenAsync(processName);
            Assert.Equal((waiting.Uid, waiting.Timestamp, "timer"), (retained.Uid, retained.Timestamp, retained.WaitingAtName));
            Assert.Equal(before.Select(t => t.Uid).Order(), (await ReadTransitionsAsync(processName)).Select(t => t.Uid).Order());
        } finally {
            await nested.DisposeAsync();
        }
    }

    public sealed class NestedRefusalTimerProcess : ProcessDefinition
    {
        internal Func<CancellationToken, ValueTask> InvokeNestedAsync { get; set; } = null!;

        public NestedRefusalTimerProcess() {
            var start = new StartEvent { Name = "start" };
            var timer = new FlowEvent {
                Name = "timer", Position = EventPosition.IntermediateCatch,
                Definition = new TimerDefinition { Name = "tick", TimerType = TimerType.Duration, TimeExpression = "PT1H" },
            };
            var execute = new ProcedureTask { Name = "execute", Body = (_, ct) => InvokeNestedAsync(ct) };
            var end = new EndEvent { Name = "end" };
            Elements.AddRange([start, timer, execute, end]);
            Flows.AddRange([
                new() { Source = start, Target = timer },
                new() { Source = timer, Target = execute, Condition = new LambdaConditionExpression { Lambda = _ => new(true) } },
                new() { Source = execute, Target = end },
            ]);
        }
    }

    public sealed class RefusingMessageProcess : ProcessDefinition
    {
        public RefusingMessageProcess() {
            var start = new StartEvent { Name = "start" };
            var message = new FlowEvent {
                Name = "approval", Position = EventPosition.IntermediateCatch, Definition = new Message { Name = "approve" },
            };
            var end = new EndEvent { Name = "end" };
            Elements.AddRange([start, message, end]);
            Flows.AddRange([
                new() { Source = start, Target = message },
                new() { Source = message, Target = end, Condition = new LambdaConditionExpression { Lambda = _ => new(false) } },
            ]);
        }
    }

    public sealed class GuardedTimerProcess : ProcessDefinition
    {
        public GuardedTimerProcess() {
            var start = new StartEvent { Name = "start" };
            var wait = new EventBasedGateway { Name = "wait" };
            var refused = new FlowEvent {
                Name = "refused", Position = EventPosition.IntermediateCatch,
                Definition = new TimerDefinition { Name = "tick", TimeExpression = "PT1H", TimerType = TimerType.Duration },
            };
            var sibling = new FlowEvent {
                Name = "sibling", Position = EventPosition.IntermediateCatch,
                Definition = new TimerDefinition { Name = "tick", TimeExpression = "PT2H", TimerType = TimerType.Duration },
            };
            var decision = new ExclusiveGateway { Name = "decide" };
            var done = new UserTask { Name = "done" };
            var end = new EndEvent { Name = "end" };
            Elements.AddRange([start, wait, refused, sibling, decision, done, end]);
            Flows.AddRange([
                new() { Source = start, Target = wait },
                new() { Source = wait, Target = refused }, new() { Source = wait, Target = sibling },
                new() { Source = refused, Target = decision },
                new() { Source = decision, Target = done, Condition = new LambdaConditionExpression { Lambda = _ => new(false) } },
                new() { Source = sibling, Target = done }, new() { Source = done, Target = end },
            ]);
        }
    }

    [Fact]
    public async Task Current_Registration_Cannot_Fire_A_Token_That_Left_The_Catch() {
        var definition = await RegisterAsync(typeof(ParallelTimerProcess));
        var process = await StartAsync(definition);
        var tokens = await ReadTokensAsync(process.CanonicalName!);
        var target = Assert.Single(tokens, token => token.WaitingAtName == "timer-a");
        var timer = Assert.Single(await ReadJobsAsync(process.CanonicalName!), job => job.Variables!["elementName"] == "timer-a");

        using (var scope = _fixture.CreateScope()) {
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>();
            var current = await repository.FindAsync([target.Uid]);
            Assert.NotNull(current);
            current.WaitingAtName = null;
            current.StateName = "task-a";
            current.State = "Active";
            await repository.UpdateAsync(current);
            await repository.CommitAsync();
        }

        await AssertStaleFiringAsync(timer, timer.ScheduleVersion);
        var remaining = await ReadTokensAsync(process.CanonicalName!);
        Assert.Equal("task-a", Assert.Single(remaining, token => token.Uid == target.Uid).StateName);
        Assert.Equal("timer-b", Assert.Single(remaining, token => token.Uid != target.Uid).WaitingAtName);
    }

    [Fact]
    public async Task Terminate_Active_Host_Disarms_Its_Boundary_Timer() {
        var definition = await RegisterAsync(typeof(BoundaryTimerBridgeProcess));
        var process    = await StartAsync(definition);

        var job = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        Assert.Equal(JobState.Active, job.State);
        var version = job.ScheduleVersion;

        await TerminateAsync(process);

        var disarmed = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        Assert.Equal(JobState.Paused, disarmed.State);
        Assert.NotEqual(version, disarmed.ScheduleVersion);
        Assert.Null(await ReadPendingExecutionAsync(job.CanonicalName!));

        await AssertStaleFiringAsync(disarmed, version);
    }

    [Fact]
    public async Task Terminate_End_Event_Disarms_The_Sibling_Timer() {
        var definition = await RegisterAsync(typeof(TerminateEndTimerProcess));
        var process    = await StartAsync(definition);

        var tokens = await ReadTokensAsync(process.CanonicalName!);
        var worker = Assert.Single(tokens, token => token.StateName == "work");
        Assert.Single(tokens, token => token.WaitingAtName == "timer-catch");
        var job = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        Assert.Equal(JobState.Active, job.State);

        await CompleteAsync(process, worker.CanonicalName);

        var disarmed = Assert.Single(await ReadJobsAsync(process.CanonicalName!));
        Assert.Equal(JobState.Paused, disarmed.State);
        Assert.Null(await ReadPendingExecutionAsync(job.CanonicalName!));
    }

    [Theory]
    [InlineData("timer-only")]
    [InlineData("bridge-only")]
    [InlineData("scheduler-only")]
    [InlineData("no-bridge")]
    public async Task Timer_And_NonTimer_Transitions_Respect_Bridge_And_Scheduler_Presence(string mode) {
        var connectionString = $"Data Source=flow-mode-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();

        var services = new ServiceCollection();
        Schemata.Tests.Shared.FlowTestCreation.Register(services);
        services.AddDbContextFactory<TestDbContext>(options => options.UseSqlite(connectionString)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataProcess, EfCoreRepository<TestDbContext, SchemataProcess>>();
        services.AddRepository<SchemataProcessToken, EfCoreRepository<TestDbContext, SchemataProcessToken>>();
        services.AddRepository<SchemataProcessTransition, EfCoreRepository<TestDbContext, SchemataProcessTransition>>();
        services.AddRepository<SchemataProcessSource, EfCoreRepository<TestDbContext, SchemataProcessSource>>();
        services.AddRepository<SchemataProcessCompensation, EfCoreRepository<TestDbContext, SchemataProcessCompensation>>();
        services.AddRepository<SchemataJob, EfCoreRepository<TestDbContext, SchemataJob>>();
        services.AddRepository<SchemataJobExecution, EfCoreRepository<TestDbContext, SchemataJobExecution>>();
        services.AddRepository<SchemataFlowEffectIntent, EfCoreRepository<TestDbContext, SchemataFlowEffectIntent>>();
        services.AddScoped<IUnitOfWork<TestDbContext>, EfCoreUnitOfWork<TestDbContext>>();
        FlowFixtureServices.AddResourceTypeResolver(
            services, typeof(SchemataProcess), typeof(SchemataProcessToken), typeof(SchemataJob), typeof(SchemataJobExecution));
        services.AddLogging();
        services.AddSchemataJsonSerializer();
        var host = WebApplication.CreateBuilder();
        var schema = new SchemataBuilder(host.Configuration, host.Environment);
        var flow = schema.UseFlow();
        if (mode is "bridge-only" or "timer-only") {
            flow.UseScheduling();
        }
        services.TryAddKeyedSingleton<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>, BpmnEngine>(FlowConstants.Engines.Bpmn);
        services.TryAddKeyedSingleton<IFlowRuntime>(FlowConstants.Engines.Bpmn,
            (sp, _) => sp.GetRequiredKeyedService<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>>(FlowConstants.Engines.Bpmn));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFlowEngineValidator, BpmnFlowEngineValidator>());

        if (mode is "scheduler-only" or "timer-only") {
            new SchemataSchedulingFeature<SchemataJob, SchemataJobExecution>().ConfigureServices(
                services, new(), new(), new ConfigurationBuilder().Build(), null!);
            services.AddSchemataSchedulingRepositoryStore();
        }
        schema.Invoke(services);

        await using var root = services.BuildServiceProvider();
        using (var init = root.CreateScope()) {
            await init.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync();
        }

        if (mode is "scheduler-only" or "timer-only") {
            var jobs = root.GetRequiredService<IScheduledJobRegistry>();
            jobs.RegisterAll(root.GetRequiredService<Microsoft.Extensions.Options.IOptions<SchemataSchedulingOptions>>().Value.Jobs.Select(job => job.JobType));
            await root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>().StartAsync(CancellationToken.None);
        }

        try {
            string timerDef;
            string nonTimerDef;
            using (var scope = root.CreateScope()) {
                var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
                timerDef = $"timer-{Guid.NewGuid():n}";
                nonTimerDef = $"plain-{Guid.NewGuid():n}";
                await registry.RegisterAsync(new() { Name = timerDef, Engine = FlowConstants.Engines.Bpmn, DefinitionType = typeof(BpmnDirectTimerBridgeProcess) });
                await registry.RegisterAsync(new() { Name = nonTimerDef, Engine = FlowConstants.Engines.Bpmn, DefinitionType = typeof(NonTimerTaskProcess) });
            }

            using (var scope = root.CreateScope()) {
                var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
                var started = await runner.StartAsync(nonTimerDef, null, null, CancellationToken.None);
                Assert.NotNull(started.CanonicalName);
            }

            using (var scope = root.CreateScope()) {
                var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
                if (mode == "timer-only") {
                    var started = await runner.StartAsync(timerDef, null, null, CancellationToken.None);
                    var timers = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
                    var timer = Assert.Single(await timers.ListAsync(q => q).ToListAsync());
                    Assert.Equal(started.CanonicalName, timer.Subject);
                    Assert.Equal("timer-catch", timer.Variables!["elementName"]);

                    await scope.ServiceProvider.GetRequiredService<IProcessRegistry>().RegisterAsync<BpmnDirectMessageBridgeProcess>(FlowConstants.Engines.Bpmn);
                    var missing = await Assert.ThrowsAsync<FailedPreconditionException>(() => runner.StartAsync(nameof(BpmnDirectMessageBridgeProcess)).AsTask());
                    Assert.Contains("message-catch", missing.Message);
                    Assert.Contains("Message", missing.Message);
                } else {
                    await Assert.ThrowsAsync<FailedPreconditionException>(async () => await runner.StartAsync(timerDef, null, null, CancellationToken.None));
                }
            }

            using (var verify = root.CreateScope()) {
                var processes = verify.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
                Assert.Equal(mode == "timer-only", await processes.AnyAsync(q => q.Where(p => p.DefinitionName == timerDef)));
            }
        } finally {
            if (mode is "scheduler-only" or "timer-only") {
                await root.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>().StopAsync(CancellationToken.None);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Due_Worker_Execution_Completes_Timer_Without_Another_Broker_Frame(bool rabbitMqBeforeFlow) {
        using var broker = new BrokerPair($"flow-timer-{Guid.NewGuid():n}", autoForward: true);
        var turns = new ConcurrentQueue<RunTimerRequest>();
        var worker = new TimerBridgeFixture {
            ConfigureBeforeFlow = rabbitMqBeforeFlow ? services => broker.ConfigureWorker(services) : null,
            ConfigureAfterFlow = rabbitMqBeforeFlow ? null : services => broker.ConfigureWorker(services),
            BeforeTimerTurn = (request, _) => {
                turns.Enqueue(request);
                return Task.CompletedTask;
            },
        };
        try {
            await worker.InitializeAsync();
            using var workerScope = worker.CreateScope();
            await workerScope.ServiceProvider.GetRequiredService<IProcessRegistry>()
                .RegisterAsync<BpmnDirectTimerBridgeProcess>(FlowConstants.Engines.Bpmn);

            var services = new ServiceCollection().AddLogging();
            services.AddSchemataJsonSerializer();
            services.AddSchemataFlow();
            broker.ConfigureClient(services);
            await using var client = services.BuildServiceProvider();
            await broker.RunWorkerAsync(workerScope.ServiceProvider, BrokerPair.Timeout, CancellationToken.None, async ct => {
                using var caller = client.CreateScope();
                var process = await caller.ServiceProvider.GetRequiredService<FlowRunner>()
                    .StartAsync(nameof(BpmnDirectTimerBridgeProcess), ct: ct);
                var request = Assert.Single(broker.Requests);
                Assert.Equal(request.DeliveryTag, await broker.WaitForAckAsync(request.DeliveryTag, BrokerPair.Timeout, ct));
                Assert.Single(broker.Replies);

                Guid executionUid;
                using (var arm = worker.CreateScope()) {
                    var jobs = arm.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
                    var job = Assert.Single(await jobs.ListAsync(q => q.Where(row => row.Subject == process.CanonicalName), ct).ToListAsync(ct));
                    var executions = arm.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
                    var pending = Assert.Single(await executions.ListAsync(
                        q => q.Where(row => row.Job == job.CanonicalName && row.State == ExecutionState.Pending), ct).ToListAsync(ct));
                    executionUid = pending.Uid;
                    pending.StartTime = DateTime.UtcNow.AddSeconds(-1);
                    await executions.UpdateAsync(pending, ct);
                    await executions.CommitAsync(ct);
                }

                await workerScope.ServiceProvider.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
                    .DispatchPendingAsync(ct);

                var turn = Assert.Single(turns);
                Assert.Equal(process.CanonicalName, turn.ProcessCanonicalName);
                Assert.Equal("timer-catch", turn.Element);
                Assert.Equal(executionUid, turn.ExecutionUid);

                using var verify = worker.CreateScope();
                var processes = verify.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
                var history = verify.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
                Assert.Equal("Completed", (await processes.FindAsync([process.Uid], ct))?.State);
                Assert.Equal(ExecutionState.Succeeded, (await history.FindAsync([executionUid], ct))?.State);
                Assert.Single(broker.Requests);
                Assert.Single(broker.Replies);
            });
        } finally {
            await worker.DisposeAsync();
        }
    }

    [Fact]
    public async Task Custom_Job_Entities_Commit_And_Roll_Back_Atomically_With_The_Process_Transaction() {
        var connectionString = $"Data Source=flow-custom-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var failAfterTimer = false;
        var rejectJoin = false;

        var services = new ServiceCollection();
        Schemata.Tests.Shared.FlowTestCreation.Register(services);
        services.AddDbContextFactory<CustomFlowTimerDbContext>(options => options.UseSqlite(connectionString)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataProcess, EfCoreRepository<CustomFlowTimerDbContext, SchemataProcess>>();
        services.AddRepository<SchemataProcessToken, EfCoreRepository<CustomFlowTimerDbContext, SchemataProcessToken>>();
        services.AddRepository<SchemataProcessTransition, EfCoreRepository<CustomFlowTimerDbContext, SchemataProcessTransition>>();
        services.AddRepository<SchemataProcessSource, EfCoreRepository<CustomFlowTimerDbContext, SchemataProcessSource>>();
        services.AddRepository<SchemataProcessCompensation, EfCoreRepository<CustomFlowTimerDbContext, SchemataProcessCompensation>>();
        services.AddRepository<FlowCustomJob, EfCoreRepository<CustomFlowTimerDbContext, FlowCustomJob>>();
        services.AddRepository<FlowCustomExecution, EfCoreRepository<CustomFlowTimerDbContext, FlowCustomExecution>>();
        services.AddScoped<IUnitOfWork<CustomFlowTimerDbContext>, EfCoreUnitOfWork<CustomFlowTimerDbContext>>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Schemata.Entity.Repository.Advisors.IRepositoryAddAdvisor<FlowCustomJob>, CustomResourceName<FlowCustomJob>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<Schemata.Entity.Repository.Advisors.IRepositoryAddAdvisor<FlowCustomExecution>, CustomResourceName<FlowCustomExecution>>());
        FlowFixtureServices.AddResourceTypeResolver(
            services, typeof(SchemataProcess), typeof(SchemataProcessToken), typeof(FlowCustomJob), typeof(FlowCustomExecution));
        services.AddLogging();
        services.AddSchemataJsonSerializer();
        services.AddSchemataFlow();
        services.TryAddKeyedSingleton<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>, BpmnEngine>(FlowConstants.Engines.Bpmn);
        services.TryAddKeyedSingleton<IFlowRuntime>(FlowConstants.Engines.Bpmn,
            (sp, _) => sp.GetRequiredKeyedService<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>>(FlowConstants.Engines.Bpmn));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFlowEngineValidator, BpmnFlowEngineValidator>());

        new SchemataSchedulingFeature<FlowCustomJob, FlowCustomExecution>().ConfigureServices(
            services, new(), new(), new ConfigurationBuilder().Build(), null!);
        services.AddScoped<RepositoryJobExecutionStore<FlowCustomJob, FlowCustomExecution>>();
        services.AddScoped<IJobExecutionStore<FlowCustomJob, FlowCustomExecution>>(sp =>
            new ToggleJoinStore<FlowCustomJob, FlowCustomExecution>(
                sp.GetRequiredService<RepositoryJobExecutionStore<FlowCustomJob, FlowCustomExecution>>(),
                () => rejectJoin));
        new SchemataFlowSchedulingFeature<FlowCustomJob, FlowCustomExecution>().ConfigureServices(
            services, new(), new(), new ConfigurationBuilder().Build(), null!);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IFlowCatchHandler>(new LateFailingCatchHandler(() => failAfterTimer)));

        await using var root = services.BuildServiceProvider();
        using (var init = root.CreateScope()) {
            await init.ServiceProvider.GetRequiredService<CustomFlowTimerDbContext>().Database.EnsureCreatedAsync();
        }
        var scheduler = root.GetRequiredService<IScheduler<FlowCustomJob, FlowCustomExecution>>();
        await scheduler.StartAsync(CancellationToken.None);

        try {
            string defName;
            using (var scope = root.CreateScope()) {
                defName = $"custom-boundary-{Guid.NewGuid():n}";
                await scope.ServiceProvider.GetRequiredService<IProcessRegistry>().RegisterAsync(new() {
                    Name = defName, Engine = FlowConstants.Engines.Bpmn, DefinitionType = typeof(BoundaryTimerBridgeProcess),
                });
            }

            // Incompatible TryJoin rolls back process creation, job, and Pending occurrence together.
            rejectJoin = true;
            using (var scope = root.CreateScope()) {
                await Assert.ThrowsAsync<FailedPreconditionException>(async () =>
                    await scope.ServiceProvider.GetRequiredService<FlowRunner>().StartAsync(defName, null, null, CancellationToken.None));
            }
            rejectJoin = false;
            using (var verify = root.CreateScope()) {
                Assert.Empty(await verify.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>().ListAsync<SchemataProcess>(null).ToListAsync());
                Assert.Empty(await verify.ServiceProvider.GetRequiredService<IRepository<FlowCustomJob>>().ListAsync<FlowCustomJob>(null).ToListAsync());
                Assert.Empty(await verify.ServiceProvider.GetRequiredService<IRepository<FlowCustomExecution>>().ListAsync<FlowCustomExecution>(null).ToListAsync());
            }

            // Normal start commits process, custom job, and custom Pending execution together.
            SchemataProcess started;
            using (var scope = root.CreateScope()) {
                started = await scope.ServiceProvider.GetRequiredService<FlowRunner>().StartAsync(defName, null, null, CancellationToken.None);
            }
            FlowCustomJob job;
            FlowCustomExecution pending;
            using (var verify = root.CreateScope()) {
                job = Assert.Single(await verify.ServiceProvider.GetRequiredService<IRepository<FlowCustomJob>>().ListAsync<FlowCustomJob>(null).ToListAsync());
                Assert.Equal(JobState.Active, job.State);
                Assert.Equal(started.CanonicalName, job.Subject);
                pending = Assert.Single(await verify.ServiceProvider.GetRequiredService<IRepository<FlowCustomExecution>>().ListAsync<FlowCustomExecution>(null).ToListAsync());
                Assert.Equal(ExecutionState.Pending, pending.State);
                Assert.Equal(job.CanonicalName, pending.Job);
                Assert.Equal(job.ScheduleVersion, pending.ScheduleVersion);
            }

            // Rolled-back revocation preserves the original Active job and Pending occurrence.
            failAfterTimer = true;
            using (var scope = root.CreateScope()) {
                await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                    await scope.ServiceProvider.GetRequiredService<FlowRunner>().TerminateAsync(started, null, CancellationToken.None));
            }
            failAfterTimer = false;
            using (var verify = root.CreateScope()) {
                var retainedJob = Assert.Single(await verify.ServiceProvider.GetRequiredService<IRepository<FlowCustomJob>>().ListAsync<FlowCustomJob>(null).ToListAsync());
                Assert.Equal(JobState.Active, retainedJob.State);
                Assert.Equal(job.ScheduleVersion, retainedJob.ScheduleVersion);
                var retainedExecution = Assert.Single(await verify.ServiceProvider.GetRequiredService<IRepository<FlowCustomExecution>>().ListAsync<FlowCustomExecution>(null).ToListAsync());
                Assert.Equal(pending.Uid, retainedExecution.Uid);
                Assert.Equal(ExecutionState.Pending, retainedExecution.State);
            }
        } finally {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    public sealed class NonInterruptingRecurringBoundaryProcess : ProcessDefinition
    {
        public NonInterruptingRecurringBoundaryProcess() {
            BindSource<Order>(projection: FlowSourceProjection.None);
            var start = new FlowEvent { Name = "start", Position = EventPosition.Start };
            var host  = new UserTask { Name = "host" };
            var boundary = new FlowEvent {
                Name         = "recurring-boundary",
                Position     = EventPosition.Boundary,
                AttachedTo   = host,
                Interrupting = false,
                Definition = new TimerDefinition {
                    Name           = "recurring-tick",
                    TimerType      = TimerType.Cycle,
                    TimeExpression = "0 * * * *",
                },
            };
            var tick = new ProcedureTask {
                Name = "record-tick",
                Body = async (context, ct) => {
                    var source = await context.SourceAsync<Order>(ct);
                    source.TaskValue += "|tick";
                },
            };
            var hostDone = new FlowEvent { Name = "host-done", Position = EventPosition.End };
            var tickDone = new FlowEvent { Name = "tick-done", Position = EventPosition.End };

            Elements.AddRange([start, host, boundary, tick, hostDone, tickDone]);
            Flows.Add(new() { Source = start, Target    = host });
            Flows.Add(new() { Source = host, Target     = hostDone });
            Flows.Add(new() { Source = boundary, Target = tick });
            Flows.Add(new() { Source = tick, Target     = tickDone });
        }
    }

    public sealed class NonTimerTaskProcess : ProcessDefinition
    {
        public NonTimerTaskProcess() {
            var start = new FlowEvent { Name = "start", Position = EventPosition.Start };
            var work  = new UserTask { Name = "work" };
            var end   = new FlowEvent { Name = "end", Position = EventPosition.End };
            Elements.AddRange([start, work, end]);
            Flows.Add(new() { Source = start, Target = work });
            Flows.Add(new() { Source = work, Target  = end });
        }
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("FlowCustomJobs")]
    [CanonicalName("jobs/{job}")]
    public sealed class FlowCustomJob : SchemataJob;

    [System.ComponentModel.DataAnnotations.Schema.Table("FlowCustomJobExecutions")]
    [CanonicalName("operations/{operation}")]
    public sealed class FlowCustomExecution : SchemataJobExecution;

    public sealed class CustomFlowTimerDbContext(DbContextOptions<CustomFlowTimerDbContext> options) : DbContext(options)
    {
        public DbSet<SchemataProcess> Processes => Set<SchemataProcess>();
        public DbSet<SchemataProcessToken> Tokens => Set<SchemataProcessToken>();
        public DbSet<SchemataProcessTransition> Transitions => Set<SchemataProcessTransition>();
        public DbSet<SchemataProcessSource> Sources => Set<SchemataProcessSource>();
        public DbSet<SchemataProcessCompensation> Compensations => Set<SchemataProcessCompensation>();
        public DbSet<FlowCustomJob> Jobs => Set<FlowCustomJob>();
        public DbSet<FlowCustomExecution> Executions => Set<FlowCustomExecution>();
    }

    private sealed class CustomResourceName<T> : Schemata.Entity.Repository.Advisors.IRepositoryAddAdvisor<T>
        where T : class, IIdentifier, ICanonicalName
    {
        public int Order => Schemata.Entity.Repository.Advisors.AdviceAddCanonicalName.DefaultOrder - 1;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<T> repository, T entity, MutationOptions options, CancellationToken ct = default) {
            entity.Name ??= $"custom-{entity.Uid:N}";
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class LateFailingCatchHandler(Func<bool> shouldFail) : IFlowCatchHandler
    {
        public bool Handles(FlowCatchKind kind) => false;
        public ValueTask ArmAsync(FlowTransitionContext context, CancellationToken ct = default) {
            if (shouldFail()) throw new InvalidOperationException("Late catch handler failure.");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ToggleJoinStore<TJob, TExecution>(
        IJobExecutionStore<TJob, TExecution> inner,
        Func<bool>                           rejectJoin
    ) : IJobExecutionStore<TJob, TExecution>
        where TJob : SchemataJob, new()
        where TExecution : SchemataJobExecution, new()
    {
        public bool TryJoin(IUnitOfWork unitOfWork) => !rejectJoin() && inner.TryJoin(unitOfWork);
        public Task<MutationResult> CreateAsync(TExecution execution, CancellationToken ct = default) => inner.CreateAsync(execution, ct);
        public ValueTask<TExecution?> FindAsync(string operation, CancellationToken ct = default) => inner.FindAsync(operation, ct);
        public ValueTask<TExecution?> FindAsync(Guid uid, CancellationToken ct = default) => inner.FindAsync(uid, ct);
        public IAsyncEnumerable<TExecution> ListActiveOccurrencesAsync(string job, Guid? version, CancellationToken ct) =>
            inner.ListActiveOccurrencesAsync(job, version, ct);
        public IAsyncEnumerable<TJob> ListActiveJobsAsync(CancellationToken ct = default) => inner.ListActiveJobsAsync(ct);
        public IAsyncEnumerable<TExecution> ListDueAsync(DateTime asOfUtc, int batchSize, (DateTime StartTime, Guid Uid)? after, CancellationToken ct) =>
            inner.ListDueAsync(asOfUtc, batchSize, after, ct);
        public Task<bool> TryClaimAsync(TExecution execution, DateTime leaseExpireUtc, CancellationToken ct = default) => inner.TryClaimAsync(execution, leaseExpireUtc, ct);
        public Task<bool> IsClaimCurrentAsync(TExecution execution, CancellationToken ct = default) => inner.IsClaimCurrentAsync(execution, ct);
        public Task<bool> TryRenewLeaseAsync(TExecution execution, DateTime leaseExpireUtc, CancellationToken ct = default) => inner.TryRenewLeaseAsync(execution, leaseExpireUtc, ct);
        public Task<bool> TryStageSettlementAsync(TExecution execution, CancellationToken ct = default) => inner.TryStageSettlementAsync(execution, ct);
        public Task<bool> TryReclaimSettlementAsync(TExecution execution, DateTime leaseExpireUtc, CancellationToken ct = default) => inner.TryReclaimSettlementAsync(execution, leaseExpireUtc, ct);
        public Task<bool> TrySettleAsync(TExecution execution, CancellationToken ct, Action? onCommitted = null) =>
            inner.TrySettleAsync(execution, ct, onCommitted);
        public Task<bool> TryRequeueAsync(TExecution execution, DateTime nextStartUtc, CancellationToken ct = default) => inner.TryRequeueAsync(execution, nextStartUtc, ct);
        public Task FailOrphanedRunningAsync(DateTime failedAtUtc, CancellationToken ct = default) => inner.FailOrphanedRunningAsync(failedAtUtc, ct);
    }

    private async Task<string> RegisterAsync(Type definition) {
        using var scope    = _fixture.CreateScope();
        var       registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
        var       name     = $"{definition.Name}-{Guid.NewGuid():n}";
        await registry.RegisterAsync(new() {
            Name           = name,
            Engine         = FlowConstants.Engines.Bpmn,
            DefinitionType = definition,
        });
        return name;
    }

    private async Task CorrelateAsync(SchemataProcess process, string message) {
        using var scope  = _fixture.CreateScope();
        var       runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        await runner.CorrelateAsync(process, message, (string?)null, null, null, CancellationToken.None);
    }

    private async Task TerminateAsync(SchemataProcess process) {
        using var scope  = _fixture.CreateScope();
        var       runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        await runner.TerminateAsync(process, null, CancellationToken.None);
    }

    private async Task CompleteAsync(SchemataProcess process, string? token) {
        using var scope  = _fixture.CreateScope();
        var       runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        await runner.CompleteAsync(process, token, null, CancellationToken.None);
    }

    private async Task AssertStaleFiringAsync(SchemataJob job, Guid version) {
        using var scope    = _fixture.CreateScope();
        var       timerJob = new FlowTimerJob<SchemataJob>();
        var exception = await Assert.ThrowsAsync<FailedPreconditionException>(() => timerJob.ExecuteAsync(new() {
            Job       = job.CanonicalName,
            Variables = job.Variables ?? new Dictionary<string, string?>(),
            Execution = new() {
                Uid             = Guid.NewGuid(),
                OccurrenceTime  = DateTime.UtcNow,
                ScheduleVersion = version,
            },
        }, new AdviceContext(scope.ServiceProvider), CancellationToken.None));
        var info = Assert.Single(exception.Details!.OfType<ErrorInfoDetail>());
        Assert.Equal(FlowResources.FLOW_TIMER_STALE_FIRING, info.Reason);
    }

    private async Task<List<SchemataProcessTransition>> ReadTransitionsAsync(string processName) {
        using var scope      = _fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>();
        return await repository.ListAsync<SchemataProcessTransition>(
            query => query.Where(t => t.Process == processName)).ToListAsync();
    }

    private async Task<SchemataJobExecution?> ReadPendingExecutionAsync(string jobCanonical) {
        using var scope      = _fixture.CreateScope();
        var       executions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        return await executions.FirstOrDefaultAsync(
            query => query.Where(current => current.Job == jobCanonical && current.State == ExecutionState.Pending));
    }

    private async Task<SchemataJobExecution> ReadExecutionAsync(Guid uid) {
        using var scope      = _fixture.CreateScope();
        var       executions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var       execution  = await executions.FindAsync([uid]);
        Assert.NotNull(execution);
        return execution;
    }

    private async Task<SchemataProcessToken> ReadTokenAsync(string processName) {
        var token = Assert.Single(await ReadTokensAsync(processName));
        Assert.Null(token.DeleteTime);
        return token;
    }

    private async Task FireExecutionAsync(SchemataJob job, SchemataJobExecution execution, ExecutionState expected = ExecutionState.Succeeded) {
        using (var scope = _fixture.CreateScope()) {
            var executions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            var pending    = await executions.FindAsync([execution.Uid]);
            Assert.NotNull(pending);
            Assert.Equal(ExecutionState.Pending, pending.State);
            pending.StartTime = DateTime.UtcNow.AddSeconds(-1);
            await executions.UpdateAsync(pending);
            await executions.CommitAsync();
        }

        await _fixture.DispatchPendingAsync();

        using var verificationScope = _fixture.CreateScope();
        var       verification      = verificationScope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var       completed         = await verification.FindAsync([execution.Uid]);
        Assert.NotNull(completed);
        Assert.Equal(expected, completed.State);
    }

    private async Task<SchemataProcess> StartAsync(string definitionName) {
        using var scope  = _fixture.CreateScope();
        var       runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        return await runner.StartAsync(definitionName, null, null, CancellationToken.None);
    }

    private async Task<SchemataProcess> StartWithSourceAsync(string definitionName, Order order) {
        var current = await ReadOrderAsync(order.Uid);
        using var scope  = _fixture.CreateScope();
        var       runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        return await runner.StartAsync(definitionName, current, null, null, CancellationToken.None);
    }

    private async Task FireAsync(SchemataJob job) {
        using (var scope = _fixture.CreateScope()) {
            var executions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            var execution = await executions.FirstOrDefaultAsync(
                query => query.Where(current => current.Job == job.CanonicalName && current.State == ExecutionState.Pending));
            Assert.NotNull(execution);

            execution.StartTime = DateTime.UtcNow.AddSeconds(-1);
            await executions.UpdateAsync(execution);
            await executions.CommitAsync();
        }

        await _fixture.DispatchPendingAsync();

        using var verificationScope = _fixture.CreateScope();
        var       verification      = verificationScope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var completed = await verification.FirstOrDefaultAsync(
            query => query.Where(current => current.Job == job.CanonicalName));
        Assert.NotNull(completed);
        Assert.Equal(ExecutionState.Succeeded, completed.State);
    }

    private async Task<List<SchemataJob>> ReadJobsAsync(string processCanonical) {
        using var scope      = _fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
        var jobs = new List<SchemataJob>();
        await foreach (var job in repository.ListAsync(
                           query => query.Where(current => current.Subject == processCanonical))) {
            jobs.Add(job);
        }

        return jobs;
    }

    private async Task<List<SchemataEventSubscription>> ReadSubscriptionsAsync(string processCanonical) {
        using var scope = _fixture.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IRepository<SchemataEventSubscription>>()
            .ListAsync(query => query.Where(row => row.Target == processCanonical)).ToListAsync();
    }

    private async Task<Order> CreateOrderAsync() {
        using var scope      = _fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<Order>>();
        var order = new Order {
            Uid           = Guid.NewGuid(),
            Name          = Guid.NewGuid().ToString("n"),
            CanonicalName = $"orders/{Guid.NewGuid():n}",
            Timestamp     = Guid.NewGuid(),
            State         = "new",
            TaskValue     = "before",
        };

        await repository.AddAsync(order);
        await repository.CommitAsync();
        return order;
    }

    private async Task<Order> ReadOrderAsync(Guid uid) {
        using var scope      = _fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<Order>>();
        var order = await repository.FindAsync([uid]);
        Assert.NotNull(order);
        return order;
    }

    private async Task<List<SchemataProcessToken>> ReadTokensAsync(string processName) {
        using var scope      = _fixture.CreateScope();
        var       repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>();
        var tokens = new List<SchemataProcessToken>();
        await foreach (var token in repository.ListAsync<SchemataProcessToken>(
                           query => query.Where(t => t.Process == processName))) {
            tokens.Add(token);
        }

        return tokens;
    }
}
