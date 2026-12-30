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
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public sealed partial class JobSettlementShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_Time_Completion_Retires_Only_Its_Own_Timer_Without_Unscheduling(bool replaceDuringCallback) {
        var trace = new ConcurrentQueue<string>();
        var clock = new TimerClock(trace);
        var observer = new Mock<IJobLifecycleObserver>();
        observer.Setup(o => o.OnUnscheduledAsync(It.IsAny<SchemataJob>(), It.IsAny<CancellationToken>()))
            .Callback(() => trace.Enqueue("unscheduled")).Returns(Task.CompletedTask);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settling = false;
        var advisor = new Mock<IRepositoryCommittedAdvisor<SchemataJobExecution>>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJobExecution>>(),
                It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Returns(async () => {
                if (replaceDuringCallback && settling && committed.TrySetResult()) {
                    await release.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                return AdviseResult.Continue;
            });
        await using var fixture = new SchedulingFixture(configure: services => services.AddSingleton<TimeProvider>(clock)
            .AddSingleton(observer.Object).AddSingleton(advisor.Object));
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var due = clock.Now.AddHours(1);
        var job = OneTime(due);
        await scheduler.ScheduleAsync(job, default);
        clock.Now = due;
        var dispatch = fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
            .DispatchPendingAsync(default);
        try {
            await fixture.BlockingJob.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            trace.Clear();
            settling = true;
            fixture.BlockingJob.Release.TrySetResult();
            if (replaceDuringCallback) {
                await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await scheduler.ScheduleAsync(OneTime(due.AddHours(2)), default);
            }
        } finally {
            fixture.BlockingJob.Release.TrySetResult();
            release.TrySetResult();
            await dispatch.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(replaceDuringCallback ? new[] { "retire", "refresh" } : new[] { "retire" }, trace.ToArray());
        var saved = Assert.IsType<SchemataJob>(await fixture.JobAsync("terminal-timer"));
        Assert.Equal(replaceDuringCallback ? JobState.Active : JobState.Completed, saved.State);
        Assert.Equal(replaceDuringCallback ? due.AddHours(2) : null, saved.NextRunTime);
        await using var scope = fixture.Services.CreateAsyncScope();
        var executions = await scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>()
            .ListAsync<SchemataJobExecution>(null).ToArrayAsync();
        Assert.Equal(ExecutionState.Succeeded, Assert.Single(executions, row => row.ScheduleVersion == job.ScheduleVersion).State);
        if (replaceDuringCallback) {
            var successor = Assert.Single(executions, row => row.ScheduleVersion == saved.ScheduleVersion);
            Assert.Equal(ExecutionState.Pending, successor.State);
            Assert.Equal(saved.NextRunTime, successor.OccurrenceTime);
        }

        static SchemataJob OneTime(DateTime time) => new() {
            Name = "terminal-timer", JobKey = BlockingJob.Key, ScheduleType = ScheduleType.OneTime,
            State = JobState.Active, NextRunTime = time,
        };
    }
}
