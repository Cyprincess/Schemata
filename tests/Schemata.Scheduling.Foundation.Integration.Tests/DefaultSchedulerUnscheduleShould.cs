using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public sealed class DefaultSchedulerUnscheduleShould
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conditional_Writes_Reject_A_Different_Job_Or_Generation_Without_Cancelling_Its_Occurrence(bool differentUid) {
        await using var fixture = new SchedulingFixture();
        await fixture.InitializeAsync();
        await using var scope = fixture.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var scheduler = services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var parent = new AdviceContext(services);
        var original = new SchemataJob {
            Name = "conditional", Key = "conditional", JobKey = BlockingJob.Key,
            State = JobState.Active, ScheduleType = ScheduleType.OneTime, NextRunTime = DateTime.UtcNow.AddDays(1),
        };
        await scheduler.ScheduleAsync(original, null, parent, default, default(ScheduleRevision));
        var revision = differentUid
            ? new ScheduleRevision(Guid.NewGuid(), original.ScheduleVersion)
            : new ScheduleRevision(original.Uid, Guid.NewGuid());
        var replacement = new SchemataJob {
            Key = original.Key, JobKey = BlockingJob.Key, State = JobState.Active,
            ScheduleType = ScheduleType.OneTime, NextRunTime = original.NextRunTime!.Value.AddDays(1),
        };

        await Assert.ThrowsAsync<ScheduleRevisionConflictException>(() => scheduler.ScheduleAsync(replacement, null, parent, default, revision));
        await Assert.ThrowsAsync<ScheduleRevisionConflictException>(() => scheduler.UnscheduleAsync(original.CanonicalName!, parent, default, revision));

        var retained = Assert.IsType<SchemataJob>(await fixture.JobAsync("conditional"));
        Assert.Equal(original.ScheduleVersion, retained.ScheduleVersion);
        Assert.Equal(original.NextRunTime, retained.NextRunTime);
        Assert.Equal(JobState.Active, retained.State);
        var executions = services.GetRequiredService<IRepository<SchemataJobExecution>>();
        var occurrence = Assert.Single(await executions.ListAsync(
            q => q.Where(row => row.Job == original.CanonicalName)).ToArrayAsync());
        Assert.Equal(original.ScheduleVersion, occurrence.ScheduleVersion);
        Assert.Equal(ExecutionState.Pending, occurrence.State);
    }

    [Fact]
    public async Task Conditional_Replacement_Of_An_Equivalent_Schedule_Fences_A_Pause_Of_The_Original() {
        await using var fixture = new SchedulingFixture();
        await fixture.InitializeAsync();
        await using var scope = fixture.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var scheduler = services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var parent = new AdviceContext(services);
        var due = fixture.Clock.Now.AddDays(1);
        var original = Declaration();
        await scheduler.ScheduleAsync(original, null, parent, default);
        var revision = new ScheduleRevision(original.Uid, original.ScheduleVersion);
        var repeated = Declaration();
        await scheduler.ScheduleAsync(repeated, null, parent, default);
        Assert.Equal(revision.Version, repeated.ScheduleVersion);

        var replacement = Declaration();
        await scheduler.ScheduleAsync(replacement, null, parent, default, revision);

        await Assert.ThrowsAsync<ScheduleRevisionConflictException>(() =>
            scheduler.UnscheduleAsync(original.CanonicalName!, parent, default, revision));
        var retained = Assert.IsType<SchemataJob>(await fixture.JobAsync("conditional"));
        Assert.Equal(original.Uid, retained.Uid);
        Assert.Equal(JobState.Active, retained.State);
        Assert.Equal(due, retained.NextRunTime);
        Assert.NotEqual(revision.Version, retained.ScheduleVersion);
        var executions = await services.GetRequiredService<IRepository<SchemataJobExecution>>()
            .ListAsync(query => query.Where(row => row.Job == retained.CanonicalName)).ToArrayAsync();
        Assert.Equal(ExecutionState.Cancelled, Assert.Single(executions, row => row.ScheduleVersion == revision.Version).State);
        var pending = Assert.Single(executions, row => row.State == ExecutionState.Pending);
        Assert.Equal(retained.ScheduleVersion, pending.ScheduleVersion);
        Assert.Equal(due, pending.StartTime);

        SchemataJob Declaration() => new() {
            Name = "conditional", Key = "conditional", JobKey = BlockingJob.Key,
            State = JobState.Active, ScheduleType = ScheduleType.OneTime, NextRunTime = due,
        };
    }

    [Theory]
    [InlineData(JobState.Active, JobState.Paused, true)]
    [InlineData(JobState.Completed, JobState.Paused, true)]
    [InlineData(JobState.Paused, JobState.Paused, false)]
    [InlineData(JobState.Failed, JobState.Failed, false)]
    [InlineData(JobState.Cancelled, JobState.Cancelled, false)]
    public async Task Unschedule_Pauses_Active_And_Completed_And_Preserves_History_And_Manual_Fires(
        JobState initial, JobState expected, bool transitioned
    ) {
        var trace = new ConcurrentQueue<string>();
        var clock = new TimerClock(trace);
        var observer = new Mock<IJobLifecycleObserver>();
        observer.Setup(o => o.OnUnscheduledAsync(It.IsAny<SchemataJob>(), It.IsAny<CancellationToken>()))
            .Callback(() => trace.Enqueue("unscheduled")).Returns(Task.CompletedTask);
        await using var fixture = new SchedulingFixture(configure: services => services.AddSingleton<TimeProvider>(clock)
            .AddSingleton(observer.Object));
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var due = clock.Now.AddHours(1);
        var job = new SchemataJob { Name = "pause", JobKey = BlockingJob.Key, State = initial, ScheduleType = ScheduleType.OneTime };
        if (initial == JobState.Active) {
            job.NextRunTime = due;
            await scheduler.ScheduleAsync(job, default);
        } else {
            job.ScheduleVersion = Guid.NewGuid();
            await using var scope = fixture.Services.CreateAsyncScope();
            var jobs = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
            await jobs.AddAsync(job);
            await jobs.CommitAsync();
        }

        var canonical = Assert.IsType<string>(job.CanonicalName);
        var history = new SchemataJobExecution {
            Job = canonical, ScheduleVersion = job.ScheduleVersion, JobKey = BlockingJob.Key, OccurrenceTime = clock.Now,
            StartTime = clock.Now, EndTime = clock.Now, State = ExecutionState.Succeeded, Output = "previous output",
        };
        await using (var scope = fixture.Services.CreateAsyncScope()) {
            var store = scope.ServiceProvider.GetRequiredService<IJobExecutionStore<SchemataJob,SchemataJobExecution>>();
            Assert.Equal(MutationResult.Applied, await store.CreateAsync(history, default));
        }
        var manual = await scheduler.TriggerAsync<BlockingJob>(new JobContext { Job = canonical, StartTime = due.AddHours(2) }, default);
        trace.Clear();

        await scheduler.UnscheduleAsync(canonical, default);
        var first = Assert.IsType<SchemataJob>(await fixture.JobAsync("pause"));
        await scheduler.UnscheduleAsync(canonical, default);
        var second = Assert.IsType<SchemataJob>(await fixture.JobAsync("pause"));
        Assert.Equal(expected, second.State);
        Assert.Equal(transitioned, second.ScheduleVersion != job.ScheduleVersion);
        Assert.Equal(first.ScheduleVersion, second.ScheduleVersion);
        var expectedTrace = initial == JobState.Active ? new[] { "retire", "unscheduled" }
            : transitioned ? new[] { "unscheduled" } : Array.Empty<string>();
        Assert.Equal(expectedTrace, trace.ToArray());

        await using var read = fixture.Services.CreateAsyncScope();
        var rows = await read.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>()
            .ListAsync(q => q.Where(row => row.Job == canonical)).ToArrayAsync();
        var manualAfter = Assert.Single(rows, row => row.OccurrenceTime is null);
        Assert.Equal((manual.Uid, manual.Timestamp, manual.StartTime, ExecutionState.Pending),
            (manualAfter.Uid, manualAfter.Timestamp, manualAfter.StartTime, manualAfter.State));
        var past = Assert.Single(rows, row => row.Uid == history.Uid);
        Assert.Equal((history.Timestamp, history.EndTime, ExecutionState.Succeeded, "previous output"),
            (past.Timestamp, past.EndTime, past.State, past.Output));
        if (initial == JobState.Active) {
            Assert.Equal(ExecutionState.Cancelled, Assert.Single(rows, row => row.OccurrenceTime == due).State);
        }
    }
}
