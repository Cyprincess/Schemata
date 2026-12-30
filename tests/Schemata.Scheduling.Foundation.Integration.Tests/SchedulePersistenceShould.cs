using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public class SchedulePersistenceShould : IAsyncLifetime
{
    private readonly SchedulingFixture _fixture = new();

    #region IAsyncLifetime Members

    public Task InitializeAsync() { return _fixture.InitializeAsync(); }

    public Task DisposeAsync() { return _fixture.DisposeAsync(); }

    #endregion

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Standalone_Store_Reads_The_Committed_Execution_After_Settling_A_Different_Instance(bool callbackThrows) {
        var execution = new SchemataJobExecution {
            State = ExecutionState.Running, Method = "inline",
            StartTime = _fixture.Clock.Now, LeaseExpireTime = _fixture.Clock.Now.AddMinutes(5),
        };
        await using (var seed = _fixture.Services.CreateAsyncScope()) {
            var executions = seed.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            await executions.AddAsync(execution);
            await executions.CommitAsync();
        }

        var name = Assert.IsType<string>(execution.CanonicalName);
        await using var scope = _fixture.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        var prior = Assert.IsType<SchemataJobExecution>(await store.FindAsync(execution.Uid, default));
        var priorByName = Assert.IsType<SchemataJobExecution>(await store.FindAsync(name, default));
        Assert.Equal(ExecutionState.Running, prior.State);
        Assert.Equal(ExecutionState.Running, priorByName.State);
        Assert.Equal(prior.Timestamp, priorByName.Timestamp);

        await using var lookup = _fixture.Services.CreateAsyncScope();
        var other = lookup.ServiceProvider.GetRequiredService<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        var candidate = Assert.IsType<SchemataJobExecution>(await other.FindAsync(name, default));
        Assert.NotSame(prior, candidate);
        Assert.NotSame(priorByName, candidate);
        var priorStamp = prior.Timestamp;
        candidate.State = ExecutionState.Cancelled;
        var failure = new InvalidOperationException("commit callback failed");
        var callbacks = 0;

        if (callbackThrows) {
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
                () => store.TrySettleAsync(candidate, default, OnCommitted)));
        } else {
            Assert.True(await store.TrySettleAsync(candidate, default, OnCommitted));
        }

        Assert.Equal(1, callbacks);
        Assert.NotEqual(priorStamp, candidate.Timestamp);
        Assert.Null(candidate.LeaseExpireTime);
        AssertCommitted(await store.FindAsync(execution.Uid, default));
        AssertCommitted(await store.FindAsync(name, default));

        void OnCommitted() {
            callbacks++;
            if (callbackThrows) throw failure;
        }

        void AssertCommitted(SchemataJobExecution? row) {
            Assert.NotNull(row);
            Assert.Equal(ExecutionState.Cancelled, row.State);
            Assert.Equal(candidate.Timestamp, row.Timestamp);
            Assert.Null(row.LeaseExpireTime);
        }
    }

    [Fact]
    public async Task One_Scope_Can_Commit_Schedule_Unschedule_And_Reschedule() {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var participant = services.GetRequiredService<IScheduleTransaction<SchemataJob, SchemataJobExecution, IUnitOfWork>>();
        var first = new SchemataJob {
            Name = "reused-slot", JobKey = BlockingJob.Key, State = JobState.Active,
            NextRunTime = _fixture.Clock.Now.AddHours(1),
        };
        await using (var schedule = services.GetRequiredService<IRepository<SchemataJob>>().Begin()) {
            await participant.ScheduleAsync(first, null, false, schedule);
            await schedule.CommitAsync();
        }

        await using (var unschedule = services.GetRequiredService<IRepository<SchemataJob>>().Begin()) {
            await participant.UnscheduleAsync(first.CanonicalName!, unschedule);
            await unschedule.CommitAsync();
        }

        var paused = Assert.IsType<SchemataJob>(await _fixture.JobAsync("reused-slot"));
        Assert.Equal(JobState.Paused, paused.State);
        var second = new SchemataJob {
            Name = "reused-slot", JobKey = "replacement", State = JobState.Active,
            NextRunTime = _fixture.Clock.Now.AddHours(2),
        };
        await using (var reschedule = services.GetRequiredService<IRepository<SchemataJob>>().Begin()) {
            await participant.ScheduleAsync(second, null, false, reschedule);
            await reschedule.CommitAsync();
        }

        var reloaded = Assert.IsType<SchemataJob>(await _fixture.JobAsync("reused-slot"));
        Assert.Equal(first.Uid, reloaded.Uid);
        Assert.Equal(JobState.Active, reloaded.State);
        Assert.Equal("replacement", reloaded.JobKey);
        Assert.Equal(second.NextRunTime, reloaded.NextRunTime);
        await using var verification = _fixture.Services.CreateAsyncScope();
        var rows = verification.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var occurrences = await rows.ListAsync(query => query.Where(row => row.Job == reloaded.CanonicalName)).ToListAsync();
        Assert.Equal(2, occurrences.Count);
        var cancelled = Assert.Single(occurrences, row => row.State == ExecutionState.Cancelled);
        Assert.Equal(first.ScheduleVersion, cancelled.ScheduleVersion);
        var pending = Assert.Single(occurrences, row => row.State == ExecutionState.Pending);
        Assert.Equal(reloaded.ScheduleVersion, pending.ScheduleVersion);
        Assert.Equal("replacement", pending.JobKey);
    }

    [Fact]
    public async Task Nested_Schedule_Can_Commit_While_The_Outer_Schedule_Rolls_Back() {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var participant = services.GetRequiredService<IScheduleTransaction<SchemataJob, SchemataJobExecution, IUnitOfWork>>();
        var due = _fixture.Clock.Now.AddHours(1);
        await using var outer = services.GetRequiredService<IRepository<SchemataJob>>().Begin();
        await participant.ScheduleAsync(new() { Name = "outer", JobKey = BlockingJob.Key, State = JobState.Active, NextRunTime = due },
            null, false, outer);

        await using (var nested = services.GetRequiredService<IRepository<SchemataJob>>().Begin()) {
            await participant.ScheduleAsync(new() { Name = "nested", JobKey = BlockingJob.Key, State = JobState.Active, NextRunTime = due },
                null, false, nested);
            await nested.CommitAsync();
        }

        await participant.ScheduleAsync(new() { Name = "outer-resumed", JobKey = BlockingJob.Key, State = JobState.Active, NextRunTime = due },
            null, false, outer);
        await outer.RollbackAsync();
        Assert.Null(await _fixture.JobAsync("outer"));
        Assert.Null(await _fixture.JobAsync("outer-resumed"));
        var committed = Assert.IsType<SchemataJob>(await _fixture.JobAsync("nested"));
        await using var verification = _fixture.Services.CreateAsyncScope();
        var rows = verification.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var occurrence = Assert.Single(await rows.ListAsync(query => query).ToListAsync());
        Assert.Equal(committed.CanonicalName, occurrence.Job);
        Assert.Equal(committed.ScheduleVersion, occurrence.ScheduleVersion);
        Assert.Equal(ExecutionState.Pending, occurrence.State);
    }

    [Fact]
    public async Task Caller_Scope_Can_Use_A_Host_Store_That_Rejects_The_Original_Transaction() {
        Action<IServiceCollection> configure = services => {
            services.AddScoped<HostStoreSelection>();
            services.AddScoped<IJobExecutionStore<SchemataJob, SchemataJobExecution>>(provider => {
                var selection = provider.GetRequiredService<HostStoreSelection>();
                var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
                store.Setup(value => value.TryJoin(It.Is<IUnitOfWork>(unit => ReferenceEquals(unit, selection.Reject))))
                     .Returns(false);
                return store.Object;
            });
            services.AddSchemataSchedulingRepositoryStore();
        };
        await using var fixture = new SchedulingFixture(configure: configure);
        await fixture.InitializeAsync();
        await using var scope = fixture.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        await using var transaction = services.GetRequiredService<IRepository<SchemataJob>>().Begin();
        services.GetRequiredService<HostStoreSelection>().Reject = transaction;
        var participant = services.GetRequiredService<IScheduleTransaction<SchemataJob, SchemataJobExecution, IUnitOfWork>>();
        var job = new SchemataJob { Name = "host-rejected", JobKey = BlockingJob.Key, State = JobState.Active,
            NextRunTime = fixture.Clock.Now.AddHours(1) };

        await Assert.ThrowsAsync<FailedPreconditionException>(() =>
            participant.ScheduleAsync(job, null, false, transaction));
        var store = Mock.Get(services.GetRequiredService<IJobExecutionStore<SchemataJob, SchemataJobExecution>>());
        store.Verify(value => value.TryJoin(transaction), Times.Once);
        await transaction.RollbackAsync();
        Assert.Null(await fixture.JobAsync("host-rejected"));
    }

    private sealed class HostStoreSelection
    {
        public IUnitOfWork? Reject { get; set; }
    }

    [Fact]
    public async Task Blocked_Settlement_Does_Not_Serialize_An_Unrelated_Schedule() {
        var interval = TimeSpan.FromHours(1);
        var now      = _fixture.Clock.Now;
        var timeout  = TimeSpan.FromSeconds(30);

        var scheduler  = _fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = _fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        var advisor    = _fixture.BlockingJobUpdateAdvisor;

        await scheduler.ScheduleAsync(new() {
            Name          = "blocking-job",
            JobKey        = BlockingJob.Key,
            ScheduleType  = ScheduleType.Periodic,
            IntervalTicks = interval.Ticks,
            NextRunTime   = now,
            ArgsJson      = "old",
            State         = JobState.Active,
        }, CancellationToken.None).WaitAsync(timeout);

        var dispatch = Task.Run(() => dispatcher.DispatchPendingAsync(CancellationToken.None));
        await _fixture.BlockingJob.Entered.Task.WaitAsync(timeout);

        advisor.Arm();
        _fixture.BlockingJob.Release.SetResult();

        await advisor.Entered.Task.WaitAsync(timeout);

        var schedule = scheduler.ScheduleAsync(new() {
            Name          = "independent-job",
            JobKey        = BlockingJob.Key,
            ScheduleType  = ScheduleType.Periodic,
            IntervalTicks = interval.Ticks,
            NextRunTime   = now.Add(interval),
            ArgsJson      = "new",
            State         = JobState.Active,
        }, CancellationToken.None);

        try {
            await schedule.WaitAsync(timeout);
            Assert.False(dispatch.IsCompleted);
        } finally {
            advisor.Release();
        }

        await dispatch.WaitAsync(timeout);

        var row = await _fixture.JobAsync("blocking-job");
        var independent = await _fixture.JobAsync("independent-job");

        Assert.NotNull(row);
        Assert.NotNull(independent);
        Assert.Equal("new", independent.ArgsJson);
        Assert.Equal("old", row.ArgsJson);
        Assert.Equal(interval.Ticks, row.IntervalTicks);
        Assert.NotNull(row.RecentRunTime);
        Assert.Null(row.RecentError);
        Assert.Equal(JobState.Active, row.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_Named_Creation_Without_A_Key_Leaves_One_Pending_Occurrence(bool linq) {
        var latch = new FirstJobInsert();
        await using var pair = await SchedulerPair.CreateAsync(linq, configure: services =>
            services.AddSingleton<IRepositoryAddAdvisor<SchemataJob>>(latch));
        using var start = new Barrier(2);
        var first = Task.Run(() => ScheduleNamedAsync(pair.First, "first"));
        var second = Task.Run(() => ScheduleNamedAsync(pair.Second, "second"));

        try {
            await latch.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        } finally {
            latch.Release.TrySetResult();
        }
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));

        await using var scope = pair.First.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
        var job = Assert.Single(await jobs.ListAsync(q => q.Where(row => row.Name == "named-race")).ToListAsync());
        Assert.Null(job.Key);
        var rows = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var pending = Assert.Single(await rows.ListAsync(q => q.Where(row =>
            row.Job == job.CanonicalName && row.State == ExecutionState.Pending)).ToListAsync());
        Assert.Equal(job.ScheduleVersion, pending.ScheduleVersion);
        Assert.Equal(job.ArgsJson, pending.ArgsJson);

        async Task ScheduleNamedAsync(IServiceProvider provider, string args) {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Concurrent schedules did not start.");
            try {
                await provider.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>().ScheduleAsync(new() {
                    Name = "named-race", JobKey = BlockingJob.Key, State = JobState.Active,
                    NextRunTime = DateTime.UtcNow.AddDays(1), ArgsJson = args,
                }, default);
            } catch (AbortedException) {
                // The store can return a conflict after its bounded write retry budget.
            }
        }
    }

    [Fact]
    public async Task Recovery_That_Loses_The_Job_Cas_Does_Not_Restore_The_Previous_Due_Time() {
        await using var fixture = new SchedulingFixture(configure: services => services
            .Configure<SchemataSchedulingOptions>(options => options.MissedFirePolicy = MissedFirePolicy.Skip));
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        var due = fixture.Clock.Now.AddMinutes(1);
        await scheduler.ScheduleAsync(new() {
            Name = "recovery-conflict", JobKey = BlockingJob.Key, State = JobState.Active, Replay = true,
            ScheduleType = ScheduleType.Periodic, NextRunTime = due, IntervalTicks = TimeSpan.FromHours(1).Ticks,
        }, default);
        fixture.Clock.Advance(TimeSpan.FromMinutes(1));
        var stale = await fixture.JobAsync("recovery-conflict");
        Assert.NotNull(stale);
        Assert.Equal(due, stale.NextRunTime);

        var advisor = fixture.BlockingJobUpdateAdvisor;
        advisor.Arm();
        var recovery = Task.Run(() => scheduler.RescheduleAsync(stale, default));
        var timeout = TimeSpan.FromSeconds(10);
        try {
            await advisor.Entered.Task.WaitAsync(timeout);
            // Give settlement a different next due time from the already staged recovery update.
            fixture.Clock.Advance(TimeSpan.FromHours(2));
            var dispatch = dispatcher.DispatchPendingAsync(default);
            await fixture.BlockingJob.Entered.Task.WaitAsync(timeout);
            fixture.BlockingJob.Release.TrySetResult();
            await dispatch.WaitAsync(timeout);
        } finally {
            fixture.BlockingJob.Release.TrySetResult();
            advisor.Release();
        }
        await recovery.WaitAsync(timeout);

        var persisted = await fixture.JobAsync("recovery-conflict");
        Assert.NotNull(persisted);
        Assert.Equal(stale.ScheduleVersion, persisted.ScheduleVersion);
        Assert.Equal(due.AddHours(3), persisted.NextRunTime);
        await using var scope = fixture.Services.CreateAsyncScope();
        var rows = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var executions = await rows.ListAsync(q => q.Where(row => row.Job == stale.CanonicalName)).ToListAsync();
        Assert.Equal(2, executions.Count);
        var completed = Assert.Single(executions, row => row.State == ExecutionState.Succeeded);
        Assert.Equal(due, completed.OccurrenceTime);
        var pending = Assert.Single(executions, row => row.State == ExecutionState.Pending);
        Assert.Equal(due.AddHours(3), pending.OccurrenceTime);
        Assert.Equal(persisted.NextRunTime, pending.StartTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_With_Unchanged_Due_Cannot_Overwrite_A_Concurrent_Pause_Or_Replacement(bool replace) {
        var scheduler = _fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var due = _fixture.Clock.Now.AddHours(1);
        var original = new SchemataJob {
            Name = "unchanged-recovery", JobKey = BlockingJob.Key, State = JobState.Active,
            ScheduleType = ScheduleType.OneTime, NextRunTime = due,
        };
        await scheduler.ScheduleAsync(original, default);
        var stale = await _fixture.JobAsync("unchanged-recovery");
        Assert.NotNull(stale);

        var advisor = _fixture.BlockingJobUpdateAdvisor;
        advisor.Arm();
        var recovery = Task.Run(() => scheduler.RescheduleAsync(stale, default));
        var timeout = TimeSpan.FromSeconds(10);
        SchemataJob winner;
        try {
            await advisor.Entered.Task.WaitAsync(timeout);
            if (replace) {
                await scheduler.ScheduleAsync(new() {
                    Name = original.Name, JobKey = BlockingJob.Key, State = JobState.Active,
                    ScheduleType = ScheduleType.OneTime, NextRunTime = due, ArgsJson = "replacement",
                }, default);
            } else {
                await scheduler.UnscheduleAsync(original.CanonicalName!, default);
            }
            winner = Assert.IsType<SchemataJob>(await _fixture.JobAsync("unchanged-recovery"));
        } finally {
            advisor.Release();
        }
        await recovery.WaitAsync(timeout);

        var persisted = Assert.IsType<SchemataJob>(await _fixture.JobAsync("unchanged-recovery"));
        Assert.Equal(replace ? JobState.Active : JobState.Paused, persisted.State);
        Assert.NotEqual(stale.ScheduleVersion, persisted.ScheduleVersion);
        Assert.Equal(winner.Timestamp, persisted.Timestamp);
        Assert.Equal(winner.ScheduleVersion, persisted.ScheduleVersion);
        await using var scope = _fixture.Services.CreateAsyncScope();
        var rows = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var executions = await rows.ListAsync(q => q.Where(row => row.Job == original.CanonicalName)).ToListAsync();
        var canceled = Assert.Single(executions, row => row.ScheduleVersion == stale.ScheduleVersion);
        Assert.Equal(ExecutionState.Cancelled, canceled.State);
        if (replace) {
            var pending = Assert.Single(executions, row => row.State == ExecutionState.Pending);
            Assert.Equal(winner.ScheduleVersion, pending.ScheduleVersion);
            Assert.Equal(due, pending.OccurrenceTime);
            Assert.Equal("replacement", pending.ArgsJson);
            Assert.Equal(2, executions.Count);
        } else {
            Assert.Single(executions);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Aborted_Post_Commit_Advisor_Propagates_Without_Replaying_The_Write(bool linq) {
        var advisor = new AbortingCommittedAdvisor();
        await using var pair = await SchedulerPair.CreateAsync(linq, configure: services =>
            services.AddSingleton<IRepositoryCommittedAdvisor<SchemataJob>>(advisor));
        var scheduler = pair.First.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var failure = await Assert.ThrowsAsync<AbortedException>(() => scheduler.ScheduleAsync(new() {
            Name = "committed", JobKey = BlockingJob.Key, State = JobState.Active, NextRunTime = DateTime.UtcNow.AddDays(1),
        }, default));

        Assert.Same(advisor.Error, failure);
        Assert.Equal(1, advisor.Calls);
        await using var scope = pair.Second.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
        var executions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var job = Assert.Single(await jobs.ListAsync(q => q.Where(row => row.Name == "committed")).ToListAsync());
        Assert.Single(await executions.ListAsync(q => q.Where(row => row.Job == job.CanonicalName)).ToListAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unschedule_Retries_A_Confirmed_Begin_Conflict_But_Not_An_Unrelated_Error(bool contention) {
        var failure = new BeginFailure();
        await using var fixture = new LinqToDbSchedulingFixture(configure: services =>
            services.AddSingleton(failure)
                .AddTransient<IRepository<SchemataJob>, BeginConflictingRepository>());
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var job = new SchemataJob {
            Name = "unschedule-retry", JobKey = BlockingJob.Key, State = JobState.Active, NextRunTime = fixture.Clock.Now.AddHours(1),
        };
        await scheduler.ScheduleAsync(job, default);
        var canonicalName = Assert.IsType<string>(job.CanonicalName);
        failure.Next = contention ? new AbortedException() : new InvalidOperationException("Begin failed.");

        if (contention) {
            await scheduler.UnscheduleAsync(canonicalName, default);
        } else {
            var expected = failure.Next;
            var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => scheduler.UnscheduleAsync(canonicalName, default));
            Assert.Same(expected, actual);
        }

        await using var scope = fixture.Services.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
        var executions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var persisted = Assert.Single(await jobs.ListAsync<SchemataJob>(null).ToListAsync());
        var execution = Assert.Single(await executions.ListAsync<SchemataJobExecution>(null).ToListAsync());
        Assert.Equal(contention ? JobState.Paused : JobState.Active, persisted.State);
        Assert.Equal(contention ? ExecutionState.Cancelled : ExecutionState.Pending, execution.State);
    }

    [Fact]
    public async Task Committed_Unschedule_Retires_The_Timer_Even_If_A_Repository_Advisor_Throws() {
        var trace = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var clock = new TimerClock(trace);
        var advisor = new AbortingCommittedAdvisor();
        await using var fixture = new SchedulingFixture(configure: services => services.AddSingleton<TimeProvider>(clock)
            .AddSingleton<IRepositoryCommittedAdvisor<SchemataJob>>(advisor));
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        advisor.Enabled = false;
        var job = new SchemataJob {
            Name = "committed-unschedule", JobKey = BlockingJob.Key, State = JobState.Active,
            ScheduleType = ScheduleType.OneTime, NextRunTime = clock.Now.AddHours(1),
        };
        await scheduler.ScheduleAsync(job, default);
        Assert.Equal(new[] { "refresh" }, trace.ToArray());
        trace.Clear();

        advisor.Enabled = true;
        var error = await Assert.ThrowsAsync<AbortedException>(() =>
            scheduler.UnscheduleAsync(Assert.IsType<string>(job.CanonicalName), default));

        Assert.Same(advisor.Error, error);
        Assert.Equal(new[] { "retire" }, trace.ToArray());
        Assert.Equal(JobState.Paused, (await fixture.JobAsync(job.Name!))?.State);
    }

    private sealed class BeginFailure
    {
        public Exception? Next { get; set; }
    }

    private sealed class BeginConflictingRepository(IServiceProvider services, Func<SchedulingDataConnection> factory, BeginFailure failure)
        : LinqToDbRepository<SchedulingDataConnection, SchemataJob>(services, factory)
    {
        public override IUnitOfWork Begin(IsolationLevel? isolationLevel = null) {
            if (failure.Next is { } error) {
                failure.Next = null;
                throw error;
            }

            return base.Begin(isolationLevel);
        }
    }

    private sealed class FirstJobInsert : IRepositoryAddAdvisor<SchemataJob>
    {
        public int Order => 0;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataJob> repository,
            SchemataJob job, MutationOptions options, CancellationToken ct) {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return AdviseResult.Continue;
        }
    }

    private sealed class AbortingCommittedAdvisor : IRepositoryCommittedAdvisor<SchemataJob>
    {
        public int Order => 0;
        internal int Calls { get; private set; }
        internal bool Enabled { get; set; } = true;
        internal AbortedException Error { get; } = new();

        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataJob> repository,
            MutationOptions options, CancellationToken ct) {
            if (!Enabled) return Task.FromResult(AdviseResult.Continue);
            Calls++;
            throw Error;
        }
    }

    [Fact]
    public async Task One_Time_Completion_Leaves_No_Active_State_Or_Next_Run_Time() {
        var scheduler  = _fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = _fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        await scheduler.ScheduleAsync(new() {
            Name         = "one-time-complete",
            JobKey       = BlockingJob.Key,
            ScheduleType = ScheduleType.OneTime,
            NextRunTime  = _fixture.Clock.Now,
            State        = JobState.Active,
        }, CancellationToken.None);

        var dispatch = dispatcher.DispatchPendingAsync(CancellationToken.None);
        await _fixture.BlockingJob.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _fixture.BlockingJob.Release.TrySetResult();
        await dispatch.WaitAsync(TimeSpan.FromSeconds(30));

        var job = await _fixture.JobAsync("one-time-complete");
        Assert.NotNull(job);
        Assert.Equal(JobState.Completed, job.State);
        Assert.Null(job.NextRunTime);
        Assert.NotNull(job.RecentRunTime);

        var (executions, scope) = _fixture.CreateScope<SchemataJobExecution>();
        using (scope) {
            var rows = await executions.ListAsync(q => q.Where(e => e.Job == job.CanonicalName)).ToListAsync();
            var row  = Assert.Single(rows);
            Assert.Equal(ExecutionState.Succeeded, row.State);
            Assert.Null(row.LeaseExpireTime);
        }
    }

    [Fact]
    public async Task Cancel_A_Due_But_Unclaimed_Occurrence() {
        var scheduler = _fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = _fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        await scheduler.ScheduleAsync(new() {
            Name = "cancel-due", JobKey = BlockingJob.Key, ScheduleType = ScheduleType.OneTime,
            NextRunTime = _fixture.Clock.Now, State = JobState.Active,
        }, CancellationToken.None);
        await scheduler.UnscheduleAsync("jobs/cancel-due", CancellationToken.None);
        await dispatcher.DispatchPendingAsync(CancellationToken.None);
        var (executions, scope) = _fixture.CreateScope<SchemataJobExecution>();
        using (scope) {
            var row = await executions.SingleOrDefaultAsync(q => q.Where(e => e.Job == "jobs/cancel-due"));
            Assert.Equal(ExecutionState.Cancelled, row!.State);
        }
        Assert.False(_fixture.BlockingJob.Entered.Task.IsCompleted);
    }

    [Fact]
    public async Task Unschedule_Of_A_Paused_Job_Does_Not_Cancel_A_Different_Generation() {
        var scheduler = _fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var original = Guid.NewGuid();
        var replacement = Guid.NewGuid();
        const string name = "jobs/versioned";
        await using (var scope = _fixture.Services.CreateAsyncScope()) {
            var jobs = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
            await jobs.AddAsync(new() { Name = "versioned", JobKey = BlockingJob.Key,
                                        State = JobState.Paused, ScheduleVersion = original });
            await jobs.CommitAsync();
            var executions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            foreach (var version in new[] { original, replacement }) {
                await executions.AddAsync(new() {
                    State = ExecutionState.Pending, Job = name, JobKey = BlockingJob.Key,
                    StartTime = _fixture.Clock.Now.AddHours(1), ScheduleVersion = version,
                    OccurrenceTime = _fixture.Clock.Now.AddHours(1),
                });
            }
            await executions.CommitAsync();
        }

        await scheduler.UnscheduleAsync(name, default);

        await using var read = _fixture.Services.CreateAsyncScope();
        var rows = await read.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>()
            .ListAsync(query => query.Where(row => row.Job == name)).ToListAsync();
        Assert.Equal(ExecutionState.Cancelled, Assert.Single(rows, row => row.ScheduleVersion == original).State);
        Assert.Equal(ExecutionState.Pending, Assert.Single(rows, row => row.ScheduleVersion == replacement).State);
    }

    public enum RestartState { Live, Expired, Staged }

    [Theory]
    [InlineData(false, RestartState.Live)]
    [InlineData(false, RestartState.Expired)]
    [InlineData(false, RestartState.Staged)]
    [InlineData(true, RestartState.Live)]
    [InlineData(true, RestartState.Expired)]
    [InlineData(true, RestartState.Staged)]
    public async Task Restart_Preserves_The_Claimed_Occurrence_And_Advances_It_Once(bool linq, RestartState state) {
        var body = new RecoveryJob();
        var clock = new MutableClock(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var pair = await SchedulerPair.CreateAsync(linq, configure: services => services
            .AddSingleton(body).AddSingleton<TimeProvider>(clock)
            .Configure<SchemataSchedulingOptions>(options => options.MissedFirePolicy = MissedFirePolicy.Skip));
        var due = clock.Now.AddMinutes(1);
        var next = due.AddHours(1);
        var expiry = due.AddMinutes(1);
        var first = pair.First.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        pair.First.GetRequiredService<IScheduledJobRegistry>().Register<RecoveryJob>(RecoveryJob.Key);
        var job = new SchemataJob {
            Name = "recover-owned", JobKey = RecoveryJob.Key, State = JobState.Active,
            ScheduleType = ScheduleType.Periodic, NextRunTime = due, IntervalTicks = TimeSpan.FromHours(1).Ticks, Replay = true,
        };
        await first.ScheduleAsync(job, default);
        clock.Advance(TimeSpan.FromMinutes(1));
        var owner = await ClaimOccurrenceAsync(pair.First, due, expiry);

        if (state == RestartState.Staged) {
            await using var scope = pair.First.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
            owner.SettlementState = ExecutionState.Succeeded;
            owner.SettlementEndTime = due;
            owner.SettlementJobState = JobState.Active;
            owner.SettlementOriginalJobState = JobState.Active;
            owner.SettlementOriginalNextRunTime = due;
            owner.SettlementRecentRunTime = due;
            owner.SettlementNextRunTime = next;
            Assert.True(await store.TryStageSettlementAsync(owner, default));
        }

        await first.StopAsync(default);
        if (state != RestartState.Live) clock.Advance(TimeSpan.FromMinutes(2));
        var registry = pair.Second.GetRequiredService<IScheduledJobRegistry>();
        registry.Register<RecoveryJob>(RecoveryJob.Key);
        await ReloadAsync(pair.Second, clock);

        await using (var read = pair.Second.CreateAsyncScope()) {
            var rows = read.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            var matching = await rows.ListAsync(q => q.Where(row => row.Job == job.CanonicalName
                && row.ScheduleVersion == owner.ScheduleVersion && row.OccurrenceTime == owner.OccurrenceTime)).ToListAsync();
            var retained = Assert.Single(matching);
            Assert.Equal(owner.Uid, retained.Uid);
            Assert.Equal(ExecutionState.Running, retained.State);
            Assert.Equal(expiry, retained.LeaseExpireTime);
            Assert.Equal(1, retained.Attempt);
            Assert.Equal(owner.SettlementState, retained.SettlementState);
        }

        var dispatcher = pair.Second.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        await dispatcher.DispatchPendingAsync(default);
        await using var verify = pair.Second.CreateAsyncScope();
        var executions = verify.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var persisted = await executions.ListAsync(q => q.Where(row => row.Job == job.CanonicalName)).ToListAsync();
        if (state == RestartState.Live) {
            Assert.Empty(body.Calls);
            Assert.Equal(ExecutionState.Running, Assert.Single(persisted).State);
            return;
        }

        var terminal = Assert.Single(persisted, row => row.Uid == owner.Uid);
        var following = Assert.Single(persisted, row => row.Uid != owner.Uid);
        Assert.Equal(ExecutionState.Succeeded, terminal.State);
        Assert.Null(terminal.SettlementState);
        Assert.Equal(state == RestartState.Staged ? 1 : 2, terminal.Attempt);
        Assert.Equal(ExecutionState.Pending, following.State);
        Assert.Equal(next, following.OccurrenceTime);
        Assert.Equal(owner.ScheduleVersion, following.ScheduleVersion);
        var jobs = verify.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
        var updated = Assert.Single(await jobs.ListAsync(q => q.Where(row => row.Uid == job.Uid)).ToListAsync());
        Assert.Equal(next, updated.NextRunTime);
        if (state == RestartState.Staged) {
            Assert.Empty(body.Calls);
        } else {
            Assert.Equal(owner.Uid, Assert.Single(body.Calls));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_Cancels_A_Duplicate_Pending_Row_Without_Touching_Independent_Owners(bool linq) {
        var clock = new MutableClock(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await using var pair = await SchedulerPair.CreateAsync(linq, configure: services =>
            services.AddSingleton<TimeProvider>(clock));
        var due = clock.Now;
        var expiry = due.AddMinutes(5);
        var first = pair.First.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var job = new SchemataJob {
            Name = "recover-mixed", JobKey = BlockingJob.Key, State = JobState.Active,
            ScheduleType = ScheduleType.OneTime, NextRunTime = due,
        };
        await first.ScheduleAsync(job, default);
        var owner = await ClaimOccurrenceAsync(pair.First, due, expiry);
        var manual = await first.TriggerAsync<BlockingJob>(new() { Job = job.CanonicalName }, default);

        var duplicate = new SchemataJobExecution {
            Job = job.CanonicalName, JobKey = job.JobKey, ScheduleVersion = job.ScheduleVersion,
            State = ExecutionState.Pending, StartTime = due, OccurrenceTime = due,
        };
        var prior = new SchemataJobExecution {
            Job = job.CanonicalName, JobKey = job.JobKey, ScheduleVersion = Guid.NewGuid(),
            State = ExecutionState.Running, StartTime = due, OccurrenceTime = due, LeaseExpireTime = due, Attempt = 1,
        };
        await using (var seed = pair.First.CreateAsyncScope()) {
            var rows = seed.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            await rows.AddAsync(duplicate);
            await rows.AddAsync(prior);
            await rows.CommitAsync();
        }

        await first.StopAsync(default);
        await ReloadAsync(pair.Second, clock);

        await using (var read = pair.Second.CreateAsyncScope()) {
            var rows = read.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            var matching = await rows.ListAsync(q => q.Where(row => row.Job == job.CanonicalName
                && row.ScheduleVersion == owner.ScheduleVersion && row.OccurrenceTime == due)).ToListAsync();
            var retained = Assert.Single(matching, row => row.State == ExecutionState.Running);
            Assert.Equal(owner.Uid, retained.Uid);
            Assert.Equal(expiry, retained.LeaseExpireTime);
            Assert.Equal(1, retained.Attempt);
            Assert.Equal(duplicate.Uid, Assert.Single(matching, row => row.State == ExecutionState.Cancelled).Uid);
            Assert.Equal(2, matching.Count);
        }

        var second = pair.Second.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        await second.UnscheduleAsync(job.CanonicalName!, default);
        await using (var read = pair.Second.CreateAsyncScope()) {
            var store = read.ServiceProvider.GetRequiredService<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
            var retained = await store.FindAsync(owner.Uid, default);
            Assert.NotNull(retained);
            Assert.Equal(ExecutionState.Running, retained.State);
            Assert.Equal(expiry, retained.LeaseExpireTime);
        }

        foreach (var uid in new[] { prior.Uid, manual.Uid }) {
            await using var scope = pair.Second.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
            var candidate = Assert.Single(await store.ListDueAsync(due, 10, null, default).ToListAsync(), row => row.Uid == uid);
            Assert.True(await store.TryClaimAsync(candidate, expiry, default));
            Assert.Equal(uid == prior.Uid ? 2 : 1, candidate.Attempt);
        }
    }

    private static async Task<SchemataJobExecution> ClaimOccurrenceAsync(IServiceProvider services, DateTime now, DateTime expiry) {
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        var occurrence = Assert.Single(await store.ListDueAsync(now, 10, null, default).ToListAsync());
        Assert.True(await store.TryClaimAsync(occurrence, expiry, default));
        return occurrence;
    }

    private static async Task ReloadAsync(IServiceProvider services, TimeProvider clock) {
        var initializer = new SchedulingInitializer<SchemataJob, SchemataJobExecution>(
            services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>(),
            services.GetRequiredService<IOptions<SchemataSchedulingOptions>>(), services,
            services.GetRequiredService<IScheduledJobRegistry>(), time: clock);
        await initializer.StartAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class RecoveryJob : IScheduledJob
    {
        public const string Key = "jobs.recovery";
        public List<Guid> Calls { get; } = new();

        public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
            Calls.Add(Assert.IsType<SchemataJobExecution>(context.Execution).Uid);
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Expired_Runner_Deadline_Leaves_Claim_And_Settlement_Reclaim_Untouched(bool staged, bool expiresDuringRestore) {
        using var caller = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        var body = new RecoveryJob();
        await using var fixture = new SchedulingFixture(configure: services => {
            services.AddSingleton(body);
            services.AddSingleton<IMessageExecutionScopeRunner>(provider =>
                new ClaimDeadlineRunner(provider.GetRequiredService<IMessageExecutionScopeFactory>(), deadline.Token));
            if (expiresDuringRestore) {
                services.AddScoped<IMessageContextPropagator>(_ => new ExpireClaimDeadline(deadline));
            }
        });
        await fixture.InitializeAsync();
        fixture.Services.GetRequiredService<IScheduledJobRegistry>().Register<RecoveryJob>(RecoveryJob.Key);

        var now = fixture.Clock.Now;
        var row = new SchemataJobExecution {
            JobKey = RecoveryJob.Key,
            State = staged ? ExecutionState.Running : ExecutionState.Pending,
            StartTime = now.AddMinutes(-2),
            LeaseExpireTime = staged ? now.AddMinutes(-1) : null,
            Attempt = staged ? 1 : 0,
            SettlementState = staged ? ExecutionState.Succeeded : null,
            SettlementEndTime = staged ? now.AddMinutes(-1) : null,
            SettlementRecentRunTime = staged ? now.AddMinutes(-1) : null,
            SettlementJobState = staged ? JobState.Completed : null,
        };
        await using (var seed = fixture.Services.CreateAsyncScope()) {
            var executions = seed.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            await executions.AddAsync(row);
            await executions.CommitAsync();
        }

        if (!expiresDuringRestore) deadline.Cancel();
        var dispatcher = fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        if (expiresDuringRestore) {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.DispatchPendingAsync(caller.Token));
            Assert.Equal(deadline.Token, error.CancellationToken);
        } else {
            await dispatcher.DispatchPendingAsync(caller.Token);
        }

        Assert.False(caller.IsCancellationRequested);
        Assert.Empty(body.Calls);
        await using var read = fixture.Services.CreateAsyncScope();
        var persisted = Assert.IsType<SchemataJobExecution>(await read.ServiceProvider
            .GetRequiredService<IJobExecutionStore<SchemataJob, SchemataJobExecution>>().FindAsync(row.Uid, default));
        Assert.Equal(row.Timestamp, persisted.Timestamp);
        Assert.Equal(row.State, persisted.State);
        Assert.Equal(row.Attempt, persisted.Attempt);
        Assert.Equal(row.LeaseExpireTime, persisted.LeaseExpireTime);
        Assert.Equal(row.SettlementState, persisted.SettlementState);
        Assert.Equal(row.SettlementEndTime, persisted.SettlementEndTime);
        Assert.Null(persisted.EndTime);
    }

    private sealed class ClaimDeadlineRunner(IMessageExecutionScopeFactory factory, CancellationToken deadline) : IMessageExecutionScopeRunner
    {
        public ValueTask<TResult> RunAsync<TResult>(MessageContext? context,
            Func<IServiceProvider, CancellationToken, ValueTask<TResult>> work, CancellationToken ct = default) =>
            new MessageExecutionScopeRunner(factory).RunAsync(context, work, deadline);
    }

    private sealed class ExpireClaimDeadline(CancellationTokenSource deadline) : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) { }

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            deadline.Cancel();
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Claim_Scope_Rejections_Do_Not_Block_The_Next_Due_Page(bool linq) {
        var clock = new MutableClock(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var body = new RecoveryJob();
        await using var pair = await SchedulerPair.CreateAsync(linq, configure: services => services
            .AddSingleton<TimeProvider>(clock).AddSingleton(body)
            .AddScoped<IMessageContextPropagator, RejectingExecutionPropagator>());
        var provider = pair.First;
        provider.GetRequiredService<IScheduledJobRegistry>().Register<RecoveryJob>(RecoveryJob.Key);
        var due = clock.Now;
        var healthy = new Guid(101, 0, 0, new byte[8]);
        await using (var seed = provider.CreateAsyncScope()) {
            var rows = seed.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            for (var i = 1; i <= 101; i++) {
                await rows.AddAsync(new() {
                    Uid = new Guid(i, 0, 0, new byte[8]), JobKey = RecoveryJob.Key, StartTime = due,
                    MessageContext = i == 101 ? null : new() { ["reject-restore"] = "true" },
                });
            }
            await rows.CommitAsync();
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await provider.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
            .DispatchPendingAsync(deadline.Token);

        await using var read = provider.CreateAsyncScope();
        var executions = await read.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>()
            .ListAsync<SchemataJobExecution>(null).ToListAsync();
        Assert.Equal(101, executions.Count);
        Assert.Equal(healthy, Assert.Single(body.Calls));
        var finished = Assert.Single(executions, row => row.Uid == healthy);
        Assert.Equal(ExecutionState.Succeeded, finished.State);
        Assert.Equal(1, finished.Attempt);
        Assert.All(executions.Where(row => row.Uid != healthy), row => {
            Assert.Equal(ExecutionState.Pending, row.State);
            Assert.Equal(0, row.Attempt);
            Assert.Null(row.LeaseExpireTime);
            Assert.Null(row.SettlementState);
            Assert.Null(row.EndTime);
        });
    }

    private sealed class RejectingExecutionPropagator : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) { }

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) =>
            items.ContainsKey("reject-restore")
                ? ValueTask.FromException(new InvalidOperationException("Execution context rejected."))
                : ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Recover_The_Same_Pending_Occurrence_Identity() {
        var scheduler = _fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var job = new SchemataJob { Name = "recover", JobKey = BlockingJob.Key, ScheduleType = ScheduleType.OneTime,
            NextRunTime = _fixture.Clock.Now.AddHours(1), State = JobState.Active, ArgsJson = "durable" };
        await scheduler.ScheduleAsync(job, CancellationToken.None);
        Guid uid;
        var (before, firstScope) = _fixture.CreateScope<SchemataJobExecution>();
        using (firstScope) uid = (await before.SingleOrDefaultAsync(q => q.Where(e => e.Job == job.CanonicalName)))!.Uid;
        await scheduler.StopAsync(CancellationToken.None);
        await scheduler.StartAsync(CancellationToken.None);
        await scheduler.RescheduleAsync((await _fixture.JobAsync("recover"))!, CancellationToken.None);
        var (after, secondScope) = _fixture.CreateScope<SchemataJobExecution>();
        using (secondScope) {
            var rows = await after.ListAsync(q => q.Where(e => e.Job == job.CanonicalName)).ToListAsync();
            var row = Assert.Single(rows);
            Assert.Equal(uid, row.Uid);
            Assert.Equal(ExecutionState.Pending, row.State);
            Assert.Equal("durable", row.ArgsJson);
            Assert.Equal(job.ScheduleVersion, row.ScheduleVersion);
        }
    }

    [Fact]
    public async Task Old_Running_Completion_Cannot_Overwrite_A_Replacement() {
        var scheduler = _fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = _fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        var now = _fixture.Clock.Now;
        await scheduler.ScheduleAsync(new() {
            Name = "replace-running", JobKey = BlockingJob.Key, ScheduleType = ScheduleType.OneTime,
            NextRunTime = now, State = JobState.Active, ArgsJson = "old",
        }, CancellationToken.None);
        var dispatch = dispatcher.DispatchPendingAsync(CancellationToken.None);
        await _fixture.BlockingJob.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        try {
            await scheduler.ScheduleAsync(new() {
                Name = "replace-running", JobKey = BlockingJob.Key, ScheduleType = ScheduleType.OneTime,
                NextRunTime = now.AddHours(1), State = JobState.Active, ArgsJson = "replacement",
            }, CancellationToken.None);
        } finally { _fixture.BlockingJob.Release.TrySetResult(); }
        await dispatch.WaitAsync(TimeSpan.FromSeconds(30));
        var job = await _fixture.JobAsync("replace-running");
        Assert.Equal(JobState.Active, job!.State);
        Assert.Equal(now.AddHours(1), job.NextRunTime);
        Assert.Equal("replacement", job.ArgsJson);
        var (executions, scope) = _fixture.CreateScope<SchemataJobExecution>();
        using (scope) {
            var rows = await executions.ListAsync(q => q.Where(e => e.Job == job.CanonicalName)).ToListAsync();
            Assert.Contains(rows, e => e.State == ExecutionState.Succeeded);
            Assert.Contains(rows, e => e.State == ExecutionState.Pending && e.ArgsJson == "replacement");
        }
    }

    [Fact]
    public async Task ScheduleSlot_Updates_ConsumerNamed_Job_And_Cancels_Its_Execution() {
        var scheduler = _fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var job = new SchemataJob {
            Key = "application:daily",
            JobKey = BlockingJob.Key,
            State = JobState.Active,
            NextRunTime = _fixture.Clock.Now.AddHours(1),
        };
        await scheduler.ScheduleAsync(job, CancellationToken.None);
        Assert.StartsWith("consumer-", job.Name);
        var name = job.CanonicalName;
        var replacement = new SchemataJob {
            Key = job.Key,
            JobKey = BlockingJob.Key,
            State = JobState.Active,
            NextRunTime = _fixture.Clock.Now.AddHours(2),
            ArgsJson = "updated",
        };
        await scheduler.ScheduleAsync(replacement, CancellationToken.None);
        Assert.Equal(name, replacement.CanonicalName);
        var stored = await _fixture.JobAsync(job.Name!);
        Assert.NotNull(stored);
        Assert.Equal("updated", stored.ArgsJson);

        await scheduler.UnscheduleAsync(name!, CancellationToken.None);
        Assert.Equal(JobState.Paused, (await _fixture.JobAsync(job.Name!))!.State);
        var (executions, scope) = _fixture.CreateScope<SchemataJobExecution>();
        using (scope) {
            var row = await executions.FirstOrDefaultAsync(query => query.Where(value => value.Job == name));
            Assert.NotNull(row);
            Assert.StartsWith("consumer-", row.Name);
            Assert.NotEqual(row.Uid.ToString("n"), row.Name);
            Assert.Equal(ExecutionState.Cancelled, row.State);
        }
    }

    [Theory]
    [InlineData("first", "second", true, true)]
    [InlineData("first", "first", true, false)]
    [InlineData("first", null, true, true)]
    [InlineData(null, null, false, true)]
    public async Task Same_Slot_Replaces_The_Occurrence_Only_When_The_Captured_Context_Changes(
        string? first, string? second, bool emitFirst, bool changed
    ) {
        await using var fixture = new SchedulingFixture(configure: services => services
            .AddScoped<ScheduleProbe>().AddScoped<IMessageContextPropagator, ScheduleProbe>());
        await fixture.InitializeAsync();
        var due = fixture.Clock.Now.AddHours(1);
        var original = await ScheduleAsync(first, emitFirst);
        var replacement = await ScheduleAsync(second, emit: true);
        Assert.Equal(original.Uid, replacement.Uid);
        Assert.Equal(original.CanonicalName, replacement.CanonicalName);
        Assert.Equal(due, replacement.NextRunTime);

        var (executions, read) = fixture.CreateScope<SchemataJobExecution>();
        using (read) {
            var rows = await executions.ListAsync(q => q.Where(row => row.Job == original.CanonicalName)).ToListAsync();
            var pending = Assert.Single(rows, row => row.State == ExecutionState.Pending);
            Assert.Equal(due, pending.OccurrenceTime);
            Assert.Equal(replacement.ScheduleVersion, pending.ScheduleVersion);
            Assert.Equal(second, pending.MessageContext!["probe"]);
            if (changed) {
                Assert.NotEqual(original.ScheduleVersion, replacement.ScheduleVersion);
                var retired = Assert.Single(rows, row => row.State == ExecutionState.Cancelled);
                Assert.Equal(original.ScheduleVersion, retired.ScheduleVersion);
                Assert.NotEqual(retired.Uid, pending.Uid);
                Assert.Equal(emitFirst, retired.MessageContext!.ContainsKey("probe"));
                if (emitFirst) Assert.Equal(first, retired.MessageContext["probe"]);
            } else {
                Assert.Equal(original.ScheduleVersion, replacement.ScheduleVersion);
                Assert.Single(rows);
            }
        }

        async Task<SchemataJob> ScheduleAsync(string? value, bool emit) {
            await using var scope = fixture.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            services.GetRequiredService<ScheduleProbe>().Value = value;
            services.GetRequiredService<ScheduleProbe>().Emit = emit;
            var job = new SchemataJob {
                Key = "application:context-slot", JobKey = BlockingJob.Key, State = JobState.Active,
                ScheduleType = ScheduleType.OneTime, NextRunTime = due,
            };
            var scheduler = services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
            await scheduler.ScheduleAsync(job, new Dictionary<string, string?> { ["region"] = "eu" }, new AdviceContext(services), default);
            return job;
        }
    }

    private sealed class ScheduleProbe : IMessageContextPropagator
    {
        public string? Value { get; set; }
        public bool Emit { get; set; }

        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            var probe = source.GetRequiredService<ScheduleProbe>();
            if (probe.Emit) items["probe"] = probe.Value;
        }

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            target.GetRequiredService<ScheduleProbe>().Value = items.GetValueOrDefault("probe");
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Supplied_Job_Name_Is_Preserved() {
        var scheduler = _fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var job = new SchemataJob {
            Name = "caller-owned", JobKey = BlockingJob.Key,
            State = JobState.Active, NextRunTime = _fixture.Clock.Now.AddHours(1),
        };
        await scheduler.ScheduleAsync(job, CancellationToken.None);
        Assert.Equal("caller-owned", job.Name);
        Assert.Equal("jobs/caller-owned", job.CanonicalName);
    }

    [Fact]
    public async Task Missing_Naming_Policy_Rejects_Job_And_Execution_Creation() {
        var fixture = new SchedulingFixture(supplyNames: false);
        await fixture.InitializeAsync();
        try {
            var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
            await Assert.ThrowsAsync<ValidationException>(() => scheduler.ScheduleAsync(new() {
                JobKey = BlockingJob.Key, State = JobState.Active, NextRunTime = fixture.Clock.Now.AddHours(1),
            }, CancellationToken.None));
            await Assert.ThrowsAsync<ValidationException>(() => scheduler.TriggerAsync<BlockingJob>(new(), CancellationToken.None));
        } finally {
            await fixture.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentSchedulers_ForANewKey_LeaveOneDurableJob(bool linq) {
        var pair = await SchedulerPair.CreateAsync(linq);
        try {
            var attempts = await Task.WhenAll(
                ScheduleAsync(pair.First, "first"),
                ScheduleAsync(pair.Second, "second"));

            Assert.All(attempts, AssertAllowedConflict);
            Assert.Equal(1, await pair.CountJobsAsync());
        } finally {
            await pair.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentSchedulers_ForAnExistingKey_LeaveOneDurableJob(bool linq) {
        var pair = await SchedulerPair.CreateAsync(linq);
        try {
            Assert.Null(await ScheduleAsync(pair.First, "seed"));

            var attempts = await Task.WhenAll(
                ScheduleAsync(pair.First, "first"),
                ScheduleAsync(pair.Second, "second"));

            Assert.All(attempts, AssertAllowedConflict);
            Assert.Equal(1, await pair.CountJobsAsync());
        } finally {
            await pair.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false, ExecutionState.Pending)]
    [InlineData(false, ExecutionState.Running)]
    [InlineData(true, ExecutionState.Pending)]
    [InlineData(true, ExecutionState.Running)]
    public async Task Concurrent_Claims_Reject_A_Stale_Snapshot(bool linq, ExecutionState initial) {
        var writeBarrier = new ClaimWriteBarrier();
        await using var pair = await SchedulerPair.CreateAsync(linq, writeBarrier);
        var now = pair.First.GetRequiredService<TimeProvider>().GetUtcNow().UtcDateTime;
        await using (var seed = pair.First.CreateAsyncScope()) {
            var rows = seed.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            await rows.AddAsync(new() { State = initial, JobKey = BlockingJob.Key, StartTime = now.AddSeconds(-2),
                                        LeaseExpireTime = initial == ExecutionState.Running ? now.AddSeconds(-1) : null });
            await rows.AddAsync(new() { State = ExecutionState.Pending, JobKey = BlockingJob.Key, StartTime = now.AddDays(1) });
            await rows.CommitAsync();
        }

        SchemataJobExecution stale;
        Guid originalStamp;
        var expiry = now.AddMinutes(1);
        await using (var left = pair.First.CreateAsyncScope())
        await using (var right = pair.Second.CreateAsyncScope()) {
            var a = left.ServiceProvider.GetRequiredService<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
            var b = right.ServiceProvider.GetRequiredService<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
            var first = Assert.Single(await a.ListDueAsync(now, 1, null, default).ToListAsync());
            var second = Assert.Single(await b.ListDueAsync(now, 1, null, default).ToListAsync());
            originalStamp = first.Timestamp;
            var future = Assert.Single(await a.ListDueAsync(now.AddDays(1), 5, null, default).ToListAsync(),
                                       row => row.Uid != first.Uid);
            Assert.False(await a.TryClaimAsync(future, expiry, default));
            var results = await Task.WhenAll(a.TryClaimAsync(first, expiry, default), b.TryClaimAsync(second, expiry, default));
            Assert.Single(results, result => result);
            stale = results[0] ? second : first;
        }

        Assert.Equal(originalStamp, stale.Timestamp);
        Assert.Equal(initial, stale.State);
        await using (var verify = pair.First.CreateAsyncScope()) {
            var store = verify.ServiceProvider.GetRequiredService<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
            Assert.False(await store.TryRenewLeaseAsync(stale, expiry.AddMinutes(1), default));
            stale.State = ExecutionState.Failed;
            Assert.False(await store.TrySettleAsync(stale, default));
        }

        await using var read = pair.Second.CreateAsyncScope();
        var persisted = await read.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>()
            .FirstOrDefaultAsync(q => q.Where(e => e.Uid == stale.Uid));
        Assert.NotNull(persisted);
        Assert.Equal(ExecutionState.Running, persisted.State);
        Assert.Equal(expiry, persisted.LeaseExpireTime);
        Assert.Equal(1, persisted.Attempt);
        Assert.NotEqual(originalStamp, persisted.Timestamp);
    }

    private sealed class ClaimWriteBarrier : IRepositoryUpdateAdvisor<SchemataJobExecution>
    {
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrivals;
        public int Order => 0;

        public async Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataJobExecution> repository,
            SchemataJobExecution row, MutationOptions options, CancellationToken ct) {
            if (row.State == ExecutionState.Running) {
                if (Interlocked.Increment(ref _arrivals) == 2) _ready.TrySetResult();
                await _ready.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            return AdviseResult.Continue;
        }
    }

    private static async Task<Exception?> ScheduleAsync(IServiceProvider services, string args) {
        var scheduler = services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        try {
            await scheduler.ScheduleAsync(new() {
                Key = "application:daily",
                JobKey = BlockingJob.Key,
                State = JobState.Active,
                NextRunTime = DateTime.UtcNow.AddDays(1),
                ArgsJson = args,
            }, CancellationToken.None);
            return null;
        } catch (Exception exception) {
            return exception;
        }
    }

    private static void AssertAllowedConflict(Exception? error) {
        Assert.True(error is null or AlreadyExistsException or AbortedException, error?.ToString());
    }

    private sealed class SchedulerPair : IAsyncDisposable
    {
        private readonly IAsyncLifetime _firstLifetime;
        private readonly IAsyncLifetime _secondLifetime;

        private SchedulerPair(
            IServiceProvider first,
            IServiceProvider second,
            IAsyncLifetime firstLifetime,
            IAsyncLifetime secondLifetime) {
            First = first;
            Second = second;
            _firstLifetime = firstLifetime;
            _secondLifetime = secondLifetime;
        }

        public IServiceProvider First { get; }
        public IServiceProvider Second { get; }

        public static async Task<SchedulerPair> CreateAsync(bool linq, IRepositoryUpdateAdvisor<SchemataJobExecution>? executionUpdate = null,
            Action<IServiceCollection>? configure = null) {
            var path = Path.Combine(Path.GetTempPath(), $"schemata-schedule-race-{Guid.NewGuid():N}.db");
            if (linq) {
                var first = new LinqToDbSchedulingFixture(path: path, executionUpdate: executionUpdate, configure: configure);
                var second = new LinqToDbSchedulingFixture(path: path, executionUpdate: executionUpdate, configure: configure);
                await first.InitializeAsync();
                await second.InitializeAsync();
                return new(first.Services, second.Services, first, second);
            }

            var efFirst = new SchedulingFixture(path: path, executionUpdate: executionUpdate, configure: configure);
            var efSecond = new SchedulingFixture(path: path, executionUpdate: executionUpdate, configure: configure);
            await efFirst.InitializeAsync();
            await efSecond.InitializeAsync();
            return new(efFirst.Services, efSecond.Services, efFirst, efSecond);
        }

        public async Task<int> CountJobsAsync() {
            using var scope = First.CreateScope();
            var jobs = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
            return await jobs.CountAsync(query => query.Where(row => row.Key == "application:daily"));
        }

        public async ValueTask DisposeAsync() {
            await _secondLifetime.DisposeAsync();
            await _firstLifetime.DisposeAsync();
        }
    }
}
