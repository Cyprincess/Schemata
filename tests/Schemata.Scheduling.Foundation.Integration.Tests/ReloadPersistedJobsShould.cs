using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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

public sealed class ReloadPersistedJobsShould
{
    [Fact]
    public async Task Pausing_A_Persisted_Only_Replaying_Cron_Prevents_Reload_From_Creating_An_Occurrence() {
        const string name = "jobs/unarmed";
        var updates = new Mock<IRepositoryUpdateAdvisor<SchemataJob>>();
        updates.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJob>>(),
            It.IsAny<SchemataJob>(), It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AdviseResult.Continue);
        await using var fixture = new SchedulingFixture(configure: services => services.AddSingleton(updates.Object));
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
        var job = new SchemataJob { Name = "unarmed", JobKey = BlockingJob.Key, State = JobState.Active, Replay = true };
        ScheduleDefinitionMapper.ApplyToJob(new CronSchedule("* * * * *"), job, fixture.Clock);
        await using (var seed = fixture.Services.CreateAsyncScope()) {
            var jobs = seed.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
            await jobs.AddAsync(job);
            await jobs.CommitAsync();
        }
        Assert.Equal(JobState.Active, (await fixture.JobAsync("unarmed"))?.State);
        Assert.Equal(0, scheduler.EntryCount);
        Assert.Empty(await ExecutionsAsync(fixture, name));

        await scheduler.UnscheduleAsync(name, CancellationToken.None);

        Assert.Equal(JobState.Paused, (await fixture.JobAsync("unarmed"))?.State);
        updates.Verify(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJob>>(),
            It.Is<SchemataJob>(row => row.Uid == job.Uid),
            It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()), Times.Once);

        await RestartAsync(fixture, scheduler);

        Assert.Equal(JobState.Paused, (await fixture.JobAsync("unarmed"))?.State);
        Assert.Equal(0, scheduler.EntryCount);
        Assert.Empty(await ExecutionsAsync(fixture, name));
        Assert.False(fixture.BlockingJob.Entered.Task.IsCompleted);
    }

    [Fact]
    public async Task Pausing_An_Armed_Job_Keeps_Only_Its_Cancelled_Occurrence_After_Reload() {
        await using var fixture = new SchedulingFixture();
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
        var job = new SchemataJob { Name = "durable", JobKey = BlockingJob.Key, State = JobState.Active };
        ScheduleDefinitionMapper.ApplyToJob(new CronSchedule("* * * * *"), job, fixture.Clock);
        await scheduler.ScheduleAsync(job, CancellationToken.None);
        var name = Assert.IsType<string>(job.CanonicalName);
        var original = Assert.Single(await ExecutionsAsync(fixture, name));
        Assert.Equal(ExecutionState.Pending, original.State);

        await scheduler.UnscheduleAsync(name, CancellationToken.None);
        await RestartAsync(fixture, scheduler);

        var persisted = Assert.IsType<SchemataJob>(await fixture.JobAsync("durable"));
        Assert.Equal(JobState.Paused, persisted.State);
        Assert.Equal(0, scheduler.EntryCount);
        var retained = Assert.Single(await ExecutionsAsync(fixture, name));
        Assert.Equal(original.Uid, retained.Uid);
        Assert.Equal(ExecutionState.Cancelled, retained.State);
        Assert.False(fixture.BlockingJob.Entered.Task.IsCompleted);
    }

    private static async Task RestartAsync(SchedulingFixture fixture, DefaultScheduler<SchemataJob, SchemataJobExecution> scheduler) {
        await scheduler.StopAsync(CancellationToken.None);
        var initializer = new SchedulingInitializer<SchemataJob, SchemataJobExecution>(scheduler,
            Options.Create(new SchemataSchedulingOptions()), fixture.Services,
            fixture.Services.GetRequiredService<IScheduledJobRegistry>(), time: fixture.Clock);
        fixture.Clock.Advance(TimeSpan.FromMinutes(2));
        await initializer.StartAsync(CancellationToken.None);
        await fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
            .DispatchPendingAsync(CancellationToken.None);
    }

    private static async Task<SchemataJobExecution[]> ExecutionsAsync(SchedulingFixture fixture, string name) {
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
        return await db.SchemataJobExecutions.Where(row => row.Job == name).ToArrayAsync();
    }
}
