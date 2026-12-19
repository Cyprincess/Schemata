using System;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Integration.Tests;

[Trait("Category", "Integration")]
public class SchedulePersistenceShould : IAsyncLifetime
{
    private readonly SchedulingFixture _fixture = new();

    #region IAsyncLifetime Members

    public Task InitializeAsync() { return _fixture.InitializeAsync(); }

    public Task DisposeAsync() { return _fixture.DisposeAsync(); }

    #endregion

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
        var scheduler = _fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = _fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        var due = _fixture.Clock.Now;
        await scheduler.ScheduleAsync(new() {
            Name = "recovery-conflict", JobKey = BlockingJob.Key, State = JobState.Active,
            ScheduleType = ScheduleType.Periodic, NextRunTime = due, IntervalTicks = TimeSpan.FromHours(1).Ticks,
        }, default);
        var stale = await _fixture.JobAsync("recovery-conflict");
        Assert.NotNull(stale);

        var advisor = _fixture.BlockingJobUpdateAdvisor;
        advisor.Arm();
        var recovery = Task.Run(() => scheduler.RescheduleAsync(stale, null, default));
        var timeout = TimeSpan.FromSeconds(10);
        try {
            await advisor.Entered.Task.WaitAsync(timeout);
            var dispatch = dispatcher.DispatchPendingAsync(default);
            await _fixture.BlockingJob.Entered.Task.WaitAsync(timeout);
            _fixture.BlockingJob.Release.TrySetResult();
            await dispatch.WaitAsync(timeout);
        } finally {
            _fixture.BlockingJob.Release.TrySetResult();
            advisor.Release();
        }
        await recovery.WaitAsync(timeout);

        var persisted = await _fixture.JobAsync("recovery-conflict");
        Assert.NotNull(persisted);
        Assert.Equal(stale.ScheduleVersion, persisted.ScheduleVersion);
        Assert.Equal(due.AddHours(1), persisted.NextRunTime);
        await using var scope = _fixture.Services.CreateAsyncScope();
        var rows = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var pending = Assert.Single(await rows.ListAsync(q => q.Where(row =>
            row.Job == stale.CanonicalName && row.State == ExecutionState.Pending)).ToListAsync());
        Assert.Equal(persisted.NextRunTime, pending.StartTime);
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
        internal AbortedException Error { get; } = new();

        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataJob> repository,
            MutationOptions options, CancellationToken ct) {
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
        await scheduler.RescheduleAsync((await _fixture.JobAsync("recover"))!, null, CancellationToken.None);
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
    public async Task Ungated_Double_Write_Raises_AbortedException() {
        var (seed, seedScope) = _fixture.CreateScope<SchemataJob>();
        using (seedScope) {
            await seed.AddAsync(new() {
                Name          = "control-job",
                JobKey        = "jobs.control",
                ScheduleType  = ScheduleType.Periodic,
                IntervalTicks = TimeSpan.FromHours(1).Ticks,
                ArgsJson      = "seed",
            });
            await seed.CommitAsync();
        }

        var (first, firstScope) = _fixture.CreateScope<SchemataJob>();
        var (second, secondScope) = _fixture.CreateScope<SchemataJob>();
        using (firstScope)
        using (secondScope) {
            var winner = await LoadAsync(first);
            var loser  = await LoadAsync(second);

            Assert.NotNull(winner);
            Assert.NotNull(loser);

            winner.ArgsJson = "winner";
            await first.UpdateAsync(winner);
            await first.CommitAsync();

            loser.RecentError = "loser";
            await second.UpdateAsync(loser);
            await Assert.ThrowsAsync<AbortedException>(() => second.CommitAsync());
        }

        var row = await _fixture.JobAsync("control-job");

        Assert.NotNull(row);
        Assert.Equal("winner", row.ArgsJson);
        Assert.Null(row.RecentError);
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
            var first = Assert.Single(await a.ListDueAsync(now, 1, default).ToListAsync());
            var second = Assert.Single(await b.ListDueAsync(now, 1, default).ToListAsync());
            originalStamp = first.Timestamp;
            var future = Assert.Single(await a.ListDueAsync(now.AddDays(1), 5, default).ToListAsync(),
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

    private static ValueTask<SchemataJob?> LoadAsync(IRepository<SchemataJob> repository) {
        return repository.FirstOrDefaultAsync<SchemataJob>(
            q => q.Where(job => job.Name == "control-job"), CancellationToken.None);
    }
}
