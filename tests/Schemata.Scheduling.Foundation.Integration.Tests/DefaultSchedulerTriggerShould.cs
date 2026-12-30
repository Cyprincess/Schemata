using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public sealed partial class DefaultSchedulerTriggerShould
{
    [Fact]
    public async Task A_Delayed_Trigger_Does_Not_Arm_A_Timer_After_Its_Execution_Is_Cancelled() {
        var trace = new ConcurrentQueue<string>();
        var clock = new TimerClock(trace);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var advisor = new Mock<IRepositoryCommittedAdvisor<SchemataJobExecution>>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJobExecution>>(),
                It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Returns(async () => {
                if (committed.TrySetResult()) await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return AdviseResult.Continue;
            });
        await using var fixture = new SchedulingFixture(configure: services => services
            .AddSingleton<TimeProvider>(clock).AddSingleton(advisor.Object));
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var operations = fixture.Services.GetRequiredService<IOperationService>();
        var fire = scheduler.TriggerAsync<BlockingJob>(new JobContext { StartTime = clock.Now.AddHours(1) }, default);
        try {
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var scope = fixture.Services.CreateAsyncScope();
            var row = Assert.Single(await scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>()
                .ListAsync<SchemataJobExecution>(null).ToArrayAsync());
            Assert.Equal(1, (await operations.CancelAsync(Assert.IsType<string>(row.CanonicalName))).Error?.Code);
        } finally {
            release.TrySetResult();
            await fire.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Empty(trace);
        Assert.False(fixture.BlockingJob.Entered.Task.IsCompleted);
    }

    [Fact]
    public async Task A_Schedule_Validated_Before_Cancellation_Does_Not_Arm_The_Retired_Occurrence() {
        var trace = new ConcurrentQueue<string>();
        var clock = new TimerClock(trace);
        var checkedSchedule = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limit = TimeSpan.FromSeconds(5);
        var advisor = new Mock<IRepositoryResultAdvisor<SchemataJob, SchemataJob, bool>>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<QueryContext<SchemataJob, SchemataJob, bool>>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (AdviceContext _, QueryContext<SchemataJob, SchemataJob, bool> query, CancellationToken ct) => {
                if (query.Result && checkedSchedule.TrySetResult()) await release.Task.WaitAsync(limit, ct);
                return AdviseResult.Continue;
            });
        await using var fixture = new SchedulingFixture(configure: services => services
            .AddSingleton<TimeProvider>(clock).AddSingleton(advisor.Object));
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
        var operations = fixture.Services.GetRequiredService<IOperationService>();
        var schedule = scheduler.ScheduleAsync(new() {
            Name = "late-one-time", JobKey = BlockingJob.Key, State = JobState.Active,
            ScheduleType = ScheduleType.OneTime, NextRunTime = clock.Now.AddHours(1),
        }, default);
        try {
            await checkedSchedule.Task.WaitAsync(limit);
            Assert.Equal(0, scheduler.EntryCount);
            await using var scope = fixture.Services.CreateAsyncScope();
            var row = Assert.Single(await scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>()
                .ListAsync<SchemataJobExecution>(null).ToArrayAsync());
            Assert.Equal(1, (await operations.CancelAsync(Assert.IsType<string>(row.CanonicalName))).Error?.Code);
        } finally {
            release.TrySetResult();
            await schedule.WaitAsync(limit);
        }

        Assert.Empty(trace);
        Assert.Equal(0, scheduler.EntryCount);
        var completed = Assert.IsType<SchemataJob>(await fixture.JobAsync("late-one-time"));
        Assert.Equal(JobState.Completed, completed.State);
        Assert.Null(completed.NextRunTime);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Cancelling_An_Independent_Fire_Preserves_The_Recurring_Occurrence(bool run, bool delayed) {
        var trace = new ConcurrentQueue<string>();
        var clock = new TimerClock(trace);
        await using var fixture = new SchedulingFixture(configure: services => services.AddSingleton<TimeProvider>(clock));
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var operations = fixture.Services.GetRequiredService<IOperationService>();
        var due = clock.Now.AddHours(1);
        var job = new SchemataJob {
            Name = "manual-fire", JobKey = BlockingJob.Key, State = JobState.Active, ScheduleType = ScheduleType.Periodic,
            NextRunTime = due, IntervalTicks = TimeSpan.FromHours(1).Ticks,
        };
        await scheduler.ScheduleAsync(job, default);
        var canonical = Assert.IsType<string>(job.CanonicalName);
        var occurrence = Assert.Single(await ReadAsync());
        string operation;
        if (run) {
            await using var scope = fixture.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var handler = new RunJobHandler<SchemataJob, SchemataJobExecution>(scheduler, services,
                services.GetRequiredService<IScheduledJobRegistry>());
            var result = await handler.HandleAsync(new() { CanonicalName = canonical }, new AdviceContext(services));
            Assert.False(result.Done);
            operation = Assert.IsType<string>(result.CanonicalName);
        } else {
            var manual = await scheduler.TriggerAsync<BlockingJob>(new JobContext {
                Job = canonical, StartTime = delayed ? clock.Now.AddHours(2) : null,
            }, default);
            operation = Assert.IsType<string>(manual.CanonicalName);
        }

        trace.Clear();
        var cancelled = await operations.CancelAsync(operation);
        Assert.True(cancelled.Done);
        Assert.Equal(1, cancelled.Error?.Code);
        Assert.Equal(delayed ? new[] { "retire" } : Array.Empty<string>(), trace.ToArray());
        var rows = await ReadAsync();
        var manualRow = Assert.Single(rows, row => row.CanonicalName == operation);
        Assert.Equal(ExecutionState.Cancelled, manualRow.State);
        Assert.Equal(clock.Now, manualRow.EndTime);
        var unchanged = Assert.Single(rows, row => row.State == ExecutionState.Pending);
        Assert.Equal(occurrence.Uid, unchanged.Uid);
        Assert.Equal(due, unchanged.OccurrenceTime);
        Assert.Equal(job.ScheduleVersion, unchanged.ScheduleVersion);
        var active = Assert.IsType<SchemataJob>(await fixture.JobAsync("manual-fire"));
        Assert.Equal(JobState.Active, active.State);
        Assert.Equal(due, active.NextRunTime);

        async Task<SchemataJobExecution[]> ReadAsync() {
            await using var scope = fixture.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>()
                .ListAsync<SchemataJobExecution>(null).ToArrayAsync();
        }
    }
}
