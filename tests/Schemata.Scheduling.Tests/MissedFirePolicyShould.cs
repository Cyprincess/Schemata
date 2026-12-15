using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Tests;

public class MissedFirePolicyShould
{
    [Fact]
    public async Task FireAll_FiresEveryMissedOccurrence_OldestFirst() {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var clock = new MutableClock(start);
        clock.Advance(TimeSpan.FromMinutes(2).Add(TimeSpan.FromSeconds(30)));
        var scheduled = CreateCronJob(start);

        await using var fixture = CreateFixture(clock, MissedFirePolicy.FireAll, scheduled);
        IScheduler<SchemataJob, SchemataJobExecution> scheduler = fixture.Scheduler;
        await scheduler.StartAsync(CancellationToken.None);
        await scheduler.ScheduleAsync(scheduled, CancellationToken.None);

        await DispatchCyclesAsync(fixture.Dispatcher, 4);

        Assert.Equal(new[] { start, start.AddMinutes(1), start.AddMinutes(2) }, fixture.Job.Fires);
    }

    [Fact]
    public async Task FireOnce_FiresExactlyOnce() {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var clock = new MutableClock(start);
        clock.Advance(TimeSpan.FromMinutes(2).Add(TimeSpan.FromSeconds(30)));
        var scheduled = CreateCronJob(start);

        await using var fixture = CreateFixture(clock, MissedFirePolicy.FireOnce, scheduled);
        IScheduler<SchemataJob, SchemataJobExecution> scheduler = fixture.Scheduler;
        await scheduler.StartAsync(CancellationToken.None);
        await scheduler.ScheduleAsync(scheduled, CancellationToken.None);

        await DispatchCyclesAsync(fixture.Dispatcher, 2);

        Assert.Equal(new[] { start.AddMinutes(2) }, fixture.Job.Fires);
    }

    [Fact]
    public async Task Skip_FiresNone() {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var clock = new MutableClock(start);
        clock.Advance(TimeSpan.FromMinutes(2).Add(TimeSpan.FromSeconds(30)));
        var scheduled = CreateCronJob(start);

        await using var fixture = CreateFixture(clock, MissedFirePolicy.Skip, scheduled);
        IScheduler<SchemataJob, SchemataJobExecution> scheduler = fixture.Scheduler;
        await scheduler.StartAsync(CancellationToken.None);
        await scheduler.ScheduleAsync(scheduled, CancellationToken.None);

        await fixture.Dispatcher.DispatchPendingAsync(CancellationToken.None);

        Assert.Empty(fixture.Job.Fires);
    }

    [Fact]
    public async Task FireAll_StopsAtMaxMissedWalk() {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var clock = new MutableClock(start);
        clock.Advance(TimeSpan.FromMinutes(4).Add(TimeSpan.FromSeconds(30)));
        var scheduled = CreateCronJob(start);

        await using var fixture = CreateFixture(clock, MissedFirePolicy.FireAll, scheduled, maxMissedWalk: 2);
        IScheduler<SchemataJob, SchemataJobExecution> scheduler = fixture.Scheduler;
        await scheduler.StartAsync(CancellationToken.None);
        await scheduler.ScheduleAsync(scheduled, CancellationToken.None);

        await DispatchCyclesAsync(fixture.Dispatcher, 3);

        Assert.Equal(new[] { start, start.AddMinutes(3) }, fixture.Job.Fires);
    }

    private static SchedulerFixture CreateFixture(
        MutableClock      clock,
        MissedFirePolicy  policy,
        SchemataJob       scheduled,
        int               maxMissedWalk = 100_000
    ) {
        var job        = new RecordingJob();
        var executions = new ExecutionStorage();
        var registry   = new DefaultScheduledJobRegistry();
        registry.Register<RecordingJob>("jobs.recording");

        var options = Options.Create(new SchemataSchedulingOptions {
            MissedFirePolicy = policy, MaxMissedWalk = maxMissedWalk,
        });
        var jobRepository = CreateJobRepository(scheduled);
        var services = new ServiceCollection().AddSingleton(jobRepository)
                                              .AddSingleton(CreateJobMutation(jobRepository))
                                              .AddSingleton<IRepository<SchemataJobExecution>>(executions.Repository)
                                              .AddSingleton(executions.Mutation)
                                              .AddSingleton<IOptions<SchemataSchedulingOptions>>(options)
                                              .AddSingleton<TimeProvider>(clock)
                                              .AddSingleton<IScheduledJobRegistry>(registry)
                                              .AddSingleton(job)
                                              .AddSchemataScheduling()
                                              .AddSchemataSchedulingRepositoryStore()
                                              .BuildServiceProvider();
        var scheduler  = services.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = new JobExecutionDispatcher<SchemataJob, SchemataJobExecution>(services, time: clock);

        return new(services, scheduler, dispatcher, job);
    }

    private static SchemataJob CreateCronJob(DateTime nextRunTime) {
        return new() {
            Name          = "recording",
            CanonicalName = "jobs/recording",
            JobKey        = "jobs.recording",
            ScheduleType  = ScheduleType.Cron,
            CronExpression = "* * * * *",
            NextRunTime   = nextRunTime,
            Replay        = true,
            State         = JobState.Active,
        };
    }

    private static async Task DispatchCyclesAsync(JobExecutionDispatcher<SchemataJob, SchemataJobExecution> dispatcher, int count) {
        for (var i = 0; i < count; i++) {
            await dispatcher.DispatchPendingAsync(CancellationToken.None);
        }
    }

    private static IRepository<SchemataJob> CreateJobRepository(SchemataJob job) {
        var repository = new Mock<IRepository<SchemataJob>>();
        repository.MatchRows(() => [job]);
        repository.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(CommittingUnitOfWork());
        repository.Setup(r => r.FirstOrDefaultAsync(
                            It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(),
                            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>> query, CancellationToken _, QueryOptions _) =>
                               ValueTask.FromResult<SchemataJob?>(query(new[] { job }.AsQueryable()).FirstOrDefault()));

        repository.Setup(r => r.AddAsync(It.IsAny<SchemataJob>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        repository.Setup(r => r.UpdateAsync(It.IsAny<SchemataJob>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        return repository.Object;
    }

    private static IResourceMutation<SchemataJob> CreateJobMutation(IRepository<SchemataJob> repository) {
        var mutation = new Mock<IResourceMutation<SchemataJob>>();
        mutation.Setup(m => m.CreateAsync(It.IsAny<SchemataJob>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
                .Returns((SchemataJob entity, IUnitOfWork? _, CancellationToken c) => CreateAsync(repository, entity, c));
        mutation.Setup(m => m.UpdateAsync(
                       It.IsAny<SchemataJob>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Schemata.Abstractions.Entities.Operations>(),
                       It.IsAny<CancellationToken>()))
                .Returns((SchemataJob entity, IUnitOfWork? _, Schemata.Abstractions.Entities.Operations _, CancellationToken c) =>
                             UpdateAsync(repository, entity, c));
        return mutation.Object;

        static async Task<MutationResult> CreateAsync(IRepository<SchemataJob> inner, SchemataJob entity, CancellationToken c) {
            await inner.AddAsync(entity, c);
            return MutationResult.Applied;
        }

        static async Task<MutationResult> UpdateAsync(IRepository<SchemataJob> inner, SchemataJob entity, CancellationToken c) {
            await inner.UpdateAsync(entity, c);
            return MutationResult.Applied;
        }
    }

    private static IUnitOfWork CommittingUnitOfWork() {
        var unit = new Mock<IUnitOfWork>();
        unit.Setup(work => work.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        unit.Setup(work => work.RollbackAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        return unit.Object;
    }

    private static async IAsyncEnumerable<SchemataJobExecution> ToAsync(IEnumerable<SchemataJobExecution> rows) {
        foreach (var row in rows) {
            yield return row;
            await Task.CompletedTask;
        }
    }

    private sealed class SchedulerFixture(
        ServiceProvider        services,
        DefaultScheduler<SchemataJob, SchemataJobExecution>       scheduler,
        JobExecutionDispatcher<SchemataJob, SchemataJobExecution> dispatcher,
        RecordingJob           job
    ) : IAsyncDisposable
    {
        internal JobExecutionDispatcher<SchemataJob, SchemataJobExecution> Dispatcher { get; } = dispatcher;

        internal RecordingJob Job { get; } = job;

        internal DefaultScheduler<SchemataJob, SchemataJobExecution> Scheduler { get; } = scheduler;

        public async ValueTask DisposeAsync() {
            await Scheduler.StopAsync(CancellationToken.None);
            await services.DisposeAsync();
        }
    }

    private sealed class ExecutionStorage
    {
        private readonly List<SchemataJobExecution> _rows = [];

        internal ExecutionStorage() {
            var unitOfWork = new Mock<IUnitOfWork>();
            unitOfWork.Setup(work => work.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

            var repository = new Mock<IRepository<SchemataJobExecution>>();
            repository.MatchRows(() => _rows);
            repository.Setup(r => r.FirstOrDefaultAsync(
                                 It.IsAny<Func<IQueryable<SchemataJobExecution>, IQueryable<SchemataJobExecution>>>(),
                                 It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                      .Returns((Func<IQueryable<SchemataJobExecution>, IQueryable<SchemataJobExecution>> query,
                                CancellationToken _, QueryOptions _) => ValueTask.FromResult<SchemataJobExecution?>(
                                  query(_rows.AsQueryable()).FirstOrDefault()));
            repository.Setup(r => r.ListAsync(
                                 It.IsAny<Func<IQueryable<SchemataJobExecution>, IQueryable<SchemataJobExecution>>>(),
                                 It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                      .Returns((Func<IQueryable<SchemataJobExecution>, IQueryable<SchemataJobExecution>> query,
                                CancellationToken _, QueryOptions _) => ToAsync(query(_rows.AsQueryable())));
            repository.Setup(r => r.Begin()).Returns(unitOfWork.Object);
            repository.Setup(r => r.AddAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                      .Callback<SchemataJobExecution, CancellationToken, MutationOptions>((row, _, _) => _rows.Add(row))
                      .ReturnsAsync(MutationResult.Applied);
            repository.Setup(r => r.UpdateAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                      .ReturnsAsync(MutationResult.Applied);
            repository.Setup(r => r.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

            Repository = repository.Object;

            var mutation = new Mock<IResourceMutation<SchemataJobExecution>>();
            mutation.Setup(m => m.CreateAsync(
                               It.IsAny<SchemataJobExecution>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
                    .Returns(async (SchemataJobExecution entity, IUnitOfWork? _, CancellationToken c) => {
                         await Repository.AddAsync(entity, c);
                         return MutationResult.Applied;
                     });
            mutation.Setup(m => m.UpdateAsync(
                               It.IsAny<SchemataJobExecution>(), It.IsAny<IUnitOfWork?>(),
                               It.IsAny<Schemata.Abstractions.Entities.Operations>(), It.IsAny<CancellationToken>()))
                    .Returns(async (SchemataJobExecution entity, IUnitOfWork? _, Schemata.Abstractions.Entities.Operations _, CancellationToken c) => {
                         await Repository.UpdateAsync(entity, c);
                         return MutationResult.Applied;
                     });
            Mutation = mutation.Object;
        }

        internal IRepository<SchemataJobExecution> Repository { get; }

        internal IResourceMutation<SchemataJobExecution> Mutation { get; }
    }

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() { return _now; }

        public void Advance(TimeSpan delta) { _now += delta; }
    }

    private sealed class RecordingJob : IScheduledJob
    {
        internal List<DateTime> Fires { get; } = [];

        public Task ExecuteAsync(JobContext context, CancellationToken ct) {
            Assert.NotNull(context.StartTime);
            Fires.Add(context.StartTime!.Value);
            return Task.CompletedTask;
        }
    }
}
