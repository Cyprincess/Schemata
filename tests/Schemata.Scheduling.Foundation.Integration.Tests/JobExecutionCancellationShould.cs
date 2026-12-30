using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Services;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public sealed class JobExecutionCancellationShould
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Running_Manual_Fire_Stops_And_Releases_Its_Local_Registration(bool cancelFromAnotherScope) {
        var trace = new ConcurrentQueue<string>();
        var body = new WaitingJob(trace);
        await using var fixture = new SchedulingFixture(configure: services => services.AddSingleton(body));
        await fixture.InitializeAsync();
        fixture.Services.GetRequiredService<IScheduledJobRegistry>().Register<WaitingJob>(WaitingJob.Key);
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var execution = await scheduler.TriggerAsync<WaitingJob>(new JobContext(), default);
        var operations = fixture.Services.GetRequiredService<IOperationService>();
        using var host = new CancellationTokenSource();
        var dispatch = fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
            .DispatchPendingAsync(host.Token);
        try {
            await body.Entered.Task.WaitAsync(Limit);
            var name = Assert.IsType<string>(execution.CanonicalName);
            var key = execution.Uid.ToString("n");
            if (cancelFromAnotherScope) {
                await using var caller = fixture.Services.CreateAsyncScope();
                var registry = caller.ServiceProvider.GetRequiredService<IActiveExecutionRegistry>();
                Assert.True(registry.Cancel(key));
            } else {
                Assert.Equal(1, (await operations.CancelAsync(name)).Error?.Code);
            }
            await body.Exited.Task.WaitAsync(Limit);
            await dispatch.WaitAsync(Limit);

            await using var read = fixture.Services.CreateAsyncScope();
            Assert.False(read.ServiceProvider.GetRequiredService<IActiveExecutionRegistry>().Cancel(key));
            if (cancelFromAnotherScope) {
                Assert.Equal(1, (await operations.CancelAsync(name)).Error?.Code);
            }
            Assert.Equal(1, (await operations.GetAsync(name)).Error?.Code);
        } finally {
            await StopDispatchAsync(host, dispatch);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_Decorated_Store_Signals_Cancellation_Before_The_Commit_Advisor(bool occurrence, bool advisorThrows) {
        var trace = new ConcurrentQueue<string>();
        var clock = new TimerClock(trace);
        var body = new WaitingJob(trace);
        var commit = new CancellationCommit(trace);
        var failure = new InvalidOperationException("commit advisor failed");
        (SchemataJobExecution Row, Guid PriorStamp)? settled = null;
        var advisor = new Mock<IRepositoryCommittedAdvisor<SchemataJobExecution>>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJobExecution>>(),
                It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Returns(async () => {
                if (!commit.Observed) return AdviseResult.Continue;
                await body.Exited.Task.WaitAsync(Limit);
                trace.Enqueue("advisor");
                if (advisorThrows) throw failure;
                return AdviseResult.Continue;
            });
        var resourceAdvisor = new Mock<IResourceMutationCommittedAdvisor<SchemataJobExecution>>();
        resourceAdvisor.Setup(a => a.Prepare(It.Is<SchemataJobExecution>(row => row.State == ExecutionState.Cancelled),
            Operations.Update))
            .Returns(() => _ => {
                trace.Enqueue("resource");
                return Task.CompletedTask;
            });
        await using var fixture = new SchedulingFixture(interceptor: commit, configure: services => services
            .AddSingleton<TimeProvider>(clock).AddSingleton(body).AddSingleton(advisor.Object).AddSingleton(resourceAdvisor.Object)
            .AddTransient<RepositoryJobExecutionStore<SchemataJob, SchemataJobExecution>>()
            .AddTransient<IJobExecutionStore<SchemataJob, SchemataJobExecution>>(provider =>
                Decorate(provider.GetRequiredService<RepositoryJobExecutionStore<SchemataJob, SchemataJobExecution>>())));
        await fixture.InitializeAsync();
        fixture.Services.GetRequiredService<IScheduledJobRegistry>().Register<WaitingJob>(WaitingJob.Key);
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var due = clock.Now.Add(Interval);
        if (occurrence) {
            await scheduler.ScheduleAsync(new() {
                Name = "decorated-cancel", JobKey = WaitingJob.Key, State = JobState.Active,
                ScheduleType = ScheduleType.OneTime, NextRunTime = due,
            }, default);
        } else {
            await scheduler.TriggerAsync<WaitingJob>(new JobContext { StartTime = due }, default);
        }
        var execution = Assert.Single(await RowsAsync(fixture));
        Assert.Equal(new[] { "refresh" }, trace.ToArray());
        var operations = fixture.Services.GetRequiredService<IOperationService>();
        var name = Assert.IsType<string>(execution.CanonicalName);
        clock.Now = due;
        using var host = new CancellationTokenSource();
        var dispatch = fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
            .DispatchPendingAsync(host.Token);
        try {
            await body.Entered.Task.WaitAsync(Limit);
            commit.Armed = true;
            if (advisorThrows) {
                Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
                    () => operations.CancelAsync(name).AsTask()));
            } else {
                Assert.Equal(1, (await operations.CancelAsync(name)).Error?.Code);
            }

            await dispatch.WaitAsync(Limit);
            Assert.Equal(new[] { "refresh", "commit", "store callback", "signal", "advisor", "resource", "retire" }, trace.ToArray());
            Assert.Equal(1, (await operations.GetAsync(name)).Error?.Code);
            var persisted = Assert.Single(await RowsAsync(fixture));
            Assert.Equal(ExecutionState.Cancelled, persisted.State);
            Assert.NotNull(settled);
            var (supplied, priorStamp) = settled.Value;
            Assert.NotEqual(priorStamp, persisted.Timestamp);
            Assert.Equal(persisted.Timestamp, supplied.Timestamp);
            Assert.Null(persisted.LeaseExpireTime);
            Assert.Null(supplied.LeaseExpireTime);
        } finally {
            await StopDispatchAsync(host, dispatch);
        }

        IJobExecutionStore<SchemataJob, SchemataJobExecution> Decorate(
            IJobExecutionStore<SchemataJob, SchemataJobExecution> inner
        ) {
            var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
            store.Setup(s => s.TryJoin(It.IsAny<IUnitOfWork>())).Returns((IUnitOfWork unit) => inner.TryJoin(unit));
            store.Setup(s => s.CreateAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>()))
                .Returns((SchemataJobExecution row, CancellationToken ct) => inner.CreateAsync(row, ct));
            store.Setup(s => s.FindAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string name, CancellationToken ct) => inner.FindAsync(name, ct));
            store.Setup(s => s.FindAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Returns((Guid uid, CancellationToken ct) => inner.FindAsync(uid, ct));
            store.Setup(s => s.ListActiveOccurrencesAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
                .Returns((string job, Guid? version, CancellationToken ct) => inner.ListActiveOccurrencesAsync(job, version, ct));
            store.Setup(s => s.ListDueAsync(It.IsAny<DateTime>(), It.IsAny<int>(),
                    It.IsAny<(DateTime StartTime, Guid Uid)?>(), It.IsAny<CancellationToken>()))
                .Returns((DateTime now, int size, (DateTime, Guid)? after, CancellationToken ct) =>
                    inner.ListDueAsync(now, size, after, ct));
            store.Setup(s => s.TryClaimAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Returns((SchemataJobExecution row, DateTime expiry, CancellationToken ct) => inner.TryClaimAsync(row, expiry, ct));
            store.Setup(s => s.IsClaimCurrentAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>()))
                .Returns((SchemataJobExecution row, CancellationToken ct) => inner.IsClaimCurrentAsync(row, ct));
            store.Setup(s => s.TrySettleAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>(), It.IsAny<Action?>()))
                .Returns((SchemataJobExecution row, CancellationToken ct, Action? onCommitted) => {
                    if (onCommitted is null) return inner.TrySettleAsync(row, ct);
                    settled = (row, row.Timestamp);
                    return inner.TrySettleAsync(row, ct, () => {
                        trace.Enqueue("store callback");
                        onCommitted();
                    });
                });
            store.Setup(s => s.FailOrphanedRunningAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Returns((DateTime now, CancellationToken ct) => inner.FailOrphanedRunningAsync(now, ct));
            return store.Object;
        }
    }

    [Fact]
    public async Task Scheduled_Cancellation_That_Loses_To_An_Explicit_Pause_Publishes_No_Effects() {
        var trace = new ConcurrentQueue<string>();
        var clock = new TimerClock(trace);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = new Mock<IRepositoryUpdateAdvisor<SchemataJobExecution>>();
        write.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJobExecution>>(),
                It.IsAny<SchemataJobExecution>(), It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Returns(async (AdviceContext _, IRepository<SchemataJobExecution> _, SchemataJobExecution row,
                MutationOptions _, CancellationToken ct) => {
                if (row.State == ExecutionState.Cancelled && entered.TrySetResult()) await release.Task.WaitAsync(Limit, ct);
                return AdviseResult.Continue;
            });
        var observer = new Mock<IJobLifecycleObserver>();
        observer.Setup(o => o.OnScheduledAsync(It.IsAny<SchemataJob>(), It.IsAny<CancellationToken>()))
            .Callback(() => trace.Enqueue("scheduled")).Returns(Task.CompletedTask);
        observer.Setup(o => o.OnUnscheduledAsync(It.IsAny<SchemataJob>(), It.IsAny<CancellationToken>()))
            .Callback(() => trace.Enqueue("unscheduled")).Returns(Task.CompletedTask);
        await using var fixture = new SchedulingFixture(executionUpdate: write.Object, configure: services => services
            .AddSingleton<TimeProvider>(clock).AddSingleton(observer.Object));
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var operations = fixture.Services.GetRequiredService<IOperationService>();
        var due = clock.Now.Add(Interval);
        var job = new SchemataJob {
            Name = "cancel-loser", JobKey = BlockingJob.Key, State = JobState.Active,
            ScheduleType = ScheduleType.Periodic, NextRunTime = due, IntervalTicks = Interval.Ticks,
        };
        await scheduler.ScheduleAsync(job, default);
        var original = Assert.Single(await RowsAsync(fixture));
        Assert.Equal(new[] { "refresh", "scheduled" }, trace.ToArray());
        trace.Clear();
        using var local = new CancellationTokenSource();
        using var signal = local.Token.Register(() => trace.Enqueue("signal"));
        using var registration = fixture.Services.GetRequiredService<IActiveExecutionRegistry>()
            .Register(original.Uid.ToString("n"), local);
        var cancellation = operations.CancelAsync(Assert.IsType<string>(original.CanonicalName)).AsTask();
        try {
            await entered.Task.WaitAsync(Limit);
            await scheduler.UnscheduleAsync(Assert.IsType<string>(job.CanonicalName), default).WaitAsync(Limit);
            Assert.Equal(new[] { "retire", "unscheduled" }, trace.ToArray());
            trace.Clear();
            var winner = Assert.Single(await RowsAsync(fixture));
            var winningJob = Assert.IsType<SchemataJob>(await fixture.JobAsync("cancel-loser"));

            release.SetResult();
            Assert.Equal(1, (await cancellation.WaitAsync(Limit)).Error?.Code);

            var result = Assert.Single(await RowsAsync(fixture));
            Assert.Equal(ExecutionState.Cancelled, result.State);
            Assert.Equal(original.Uid, result.Uid);
            Assert.Equal(winner.Timestamp, result.Timestamp);
            var paused = Assert.IsType<SchemataJob>(await fixture.JobAsync("cancel-loser"));
            Assert.Equal(JobState.Paused, paused.State);
            Assert.NotEqual(job.ScheduleVersion, paused.ScheduleVersion);
            Assert.Equal(winningJob.ScheduleVersion, paused.ScheduleVersion);
            Assert.Equal(winningJob.Timestamp, paused.Timestamp);
            Assert.Equal(due, paused.NextRunTime);
            Assert.Empty(trace);
        } finally {
            release.TrySetResult();
            await cancellation.WaitAsync(Limit);
        }
    }

    [Theory]
    [InlineData(ScheduleType.Periodic, false, false, false)]
    [InlineData(ScheduleType.Periodic, true, false, false)]
    [InlineData(ScheduleType.Periodic, false, true, false)]
    [InlineData(ScheduleType.Periodic, true, true, false)]
    [InlineData(ScheduleType.Cron, false, false, false)]
    [InlineData(ScheduleType.OneTime, false, false, false)]
    [InlineData(ScheduleType.OneTime, false, false, true)]
    public async Task Confirmed_Cancellation_Reaches_The_Body_Before_Commit_Advisors_And_Timer_Work(
        ScheduleType type, bool cancelRequest, bool observerThrows, bool tokenCallbackThrows
    ) {
        var trace = new ConcurrentQueue<string>();
        var clock = new TimerClock(trace);
        var tokenFailure = tokenCallbackThrows ? new InvalidOperationException("token callback failed") : null;
        var body = new WaitingJob(trace, tokenFailure);
        var commit = new CancellationCommit(trace);
        using var request = new CancellationTokenSource();
        var advisor = new Mock<IRepositoryCommittedAdvisor<SchemataJobExecution>>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJobExecution>>(),
                It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Returns(async () => {
                if (commit.Observed) {
                    if (cancelRequest) request.Cancel();
                    await body.Exited.Task.WaitAsync(Limit);
                }
                return AdviseResult.Continue;
            });
        var observer = new Mock<IJobLifecycleObserver>();
        observer.Setup(o => o.OnScheduledAsync(It.IsAny<SchemataJob>(), It.IsAny<CancellationToken>()))
            .Returns(async (SchemataJob job, CancellationToken ct) => {
                if (!commit.Observed) return;
                await body.Exited.Task.WaitAsync(Limit);
                ct.ThrowIfCancellationRequested();
                trace.Enqueue($"scheduled:{job.NextRunTime:HH:mm}");
                if (observerThrows) throw new InvalidOperationException("observer failed");
            });
        var lastObserver = new Mock<IJobLifecycleObserver>();
        lastObserver.Setup(o => o.OnScheduledAsync(It.IsAny<SchemataJob>(), It.IsAny<CancellationToken>()))
            .Returns(() => {
                if (commit.Observed) trace.Enqueue("next observer");
                return Task.CompletedTask;
            });
        observer.Setup(o => o.OnUnscheduledAsync(It.IsAny<SchemataJob>(), It.IsAny<CancellationToken>()))
            .Callback(() => trace.Enqueue("unscheduled")).Returns(Task.CompletedTask);
        await using var fixture = new SchedulingFixture(interceptor: commit, configure: services => services
            .AddSingleton<TimeProvider>(clock).AddSingleton(body).AddSingleton(advisor.Object)
            .AddSingleton(observer.Object).AddSingleton(lastObserver.Object));
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var registry = fixture.Services.GetRequiredService<IScheduledJobRegistry>();
        registry.Register<WaitingJob>(WaitingJob.Key);
        var operations = fixture.Services.GetRequiredService<IOperationService>();
        var due = clock.Now.Add(Interval);
        var job = new SchemataJob {
            Name = "cancel-order", JobKey = WaitingJob.Key, State = JobState.Active, ScheduleType = type,
            NextRunTime = due, IntervalTicks = type == ScheduleType.Periodic ? Interval.Ticks : null,
            CronExpression = type == ScheduleType.Cron ? "0 0 30 2 *" : null,
        };
        await scheduler.ScheduleAsync(job, default);
        var initial = Assert.Single(await RowsAsync(fixture));
        using var other = new CancellationTokenSource();
        using var otherOwner = fixture.Services.GetRequiredService<IActiveExecutionRegistry>().Register(Guid.NewGuid().ToString("n"), other);
        using var host = new CancellationTokenSource();
        clock.Now = due;
        var dispatch = fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
            .DispatchPendingAsync(host.Token);
        try {
            await body.Entered.Task.WaitAsync(Limit);
            trace.Clear();
            commit.Armed = true;
            var name = Assert.IsType<string>(initial.CanonicalName);
            if (tokenFailure is not null) {
                var error = await Assert.ThrowsAsync<AggregateException>(() => operations.CancelAsync(name, request.Token).AsTask());
                Assert.Same(tokenFailure, Assert.Single(error.InnerExceptions));
            } else if (cancelRequest) {
                var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => operations.CancelAsync(name, request.Token).AsTask());
                Assert.Equal(request.Token, error.CancellationToken);
            } else {
                Assert.Equal(1, (await operations.CancelAsync(name, request.Token)).Error?.Code);
            }

            Assert.Equal(1, (await operations.GetAsync(name)).Error?.Code);
            Assert.False(other.IsCancellationRequested);
            var expected = type == ScheduleType.Periodic
                ? new[] { "commit", "signal", "retire", "refresh", "scheduled:02:00", "next observer" }
                : new[] { "commit", "signal", "retire" };
            Assert.Equal(expected, trace.ToArray());
            await Assert.ThrowsAsync<FailedPreconditionException>(() => operations.CancelAsync(name).AsTask());
            Assert.Equal(expected, trace.ToArray());

            var rows = await RowsAsync(fixture);
            var terminal = Assert.Single(rows, row => row.Uid == initial.Uid);
            Assert.Equal(ExecutionState.Cancelled, terminal.State);
            Assert.Null(terminal.LeaseExpireTime);
            var persisted = Assert.IsType<SchemataJob>(await fixture.JobAsync("cancel-order"));
            Assert.Equal(job.ScheduleVersion, persisted.ScheduleVersion);
            if (type == ScheduleType.Periodic) {
                var successor = Assert.Single(rows, row => row.State == ExecutionState.Pending);
                Assert.Equal(due.Add(Interval), successor.OccurrenceTime);
                Assert.Equal(job.ScheduleVersion, successor.ScheduleVersion);
                Assert.Equal(successor.OccurrenceTime, persisted.NextRunTime);
            } else {
                Assert.Single(rows);
                Assert.Null(persisted.NextRunTime);
                Assert.Equal(type == ScheduleType.OneTime ? JobState.Completed : JobState.Active, persisted.State);
            }
        } finally {
            await StopDispatchAsync(host, dispatch);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Rollback_Or_Unknown_Commit_Does_Not_Signal_Or_Change_The_Timer(bool unknown, bool manual) {
        var trace = new ConcurrentQueue<string>();
        var clock = new TimerClock(trace);
        var body = new WaitingJob(trace);
        var failure = new AbortedException("cancellation was not confirmed");
        var commit = new CancellationCommit(trace) { Failure = unknown ? failure : null };
        var write = new Mock<IRepositoryUpdateAdvisor<SchemataJobExecution>>();
        write.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJobExecution>>(),
                It.IsAny<SchemataJobExecution>(), It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
            .Returns((AdviceContext _, IRepository<SchemataJobExecution> _, SchemataJobExecution execution, MutationOptions _, CancellationToken _) =>
                !unknown && execution.State == ExecutionState.Cancelled
                    ? Task.FromException<AdviseResult>(new InvalidOperationException("cancel write rejected"))
                    : Task.FromResult(AdviseResult.Continue));
        await using var fixture = new SchedulingFixture(executionUpdate: write.Object, interceptor: commit,
            configure: services => services.AddSingleton<TimeProvider>(clock).AddSingleton(body));
        await fixture.InitializeAsync();
        fixture.Services.GetRequiredService<IScheduledJobRegistry>().Register<WaitingJob>(WaitingJob.Key);
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var due = clock.Now.Add(Interval);
        if (manual) {
            await scheduler.TriggerAsync<WaitingJob>(new JobContext { StartTime = due }, default);
        } else {
            await scheduler.ScheduleAsync(new() {
                Name = "uncertain-cancel", JobKey = WaitingJob.Key, State = JobState.Active,
                ScheduleType = ScheduleType.OneTime, NextRunTime = due,
            }, default);
        }
        Assert.Equal(new[] { "refresh" }, trace.ToArray());
        var name = Assert.IsType<string>(Assert.Single(await RowsAsync(fixture)).CanonicalName);
        var operations = fixture.Services.GetRequiredService<IOperationService>();
        using var host = new CancellationTokenSource();
        clock.Now = due;
        var dispatch = fixture.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
            .DispatchPendingAsync(host.Token);
        try {
            await body.Entered.Task.WaitAsync(Limit);
            trace.Clear();
            commit.Armed = true;
            if (unknown) {
                Assert.Same(failure, await Assert.ThrowsAsync<AbortedException>(() => operations.CancelAsync(name).AsTask()));
                Assert.Equal(new[] { "commit" }, trace.ToArray());
            } else {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => operations.CancelAsync(name).AsTask());
                Assert.Equal("cancel write rejected", error.Message);
                Assert.Empty(trace);
            }
            Assert.False(body.Exited.Task.IsCompleted);
            Assert.Equal(unknown ? 1 : null, (await operations.GetAsync(name)).Error?.Code);
            if (!manual) {
                Assert.Equal(unknown ? null : due, (await fixture.JobAsync("uncertain-cancel"))?.NextRunTime);
            }
        } finally {
            await StopDispatchAsync(host, dispatch);
        }
    }

    private static async Task StopDispatchAsync(CancellationTokenSource host, Task dispatch) {
        await host.CancelAsync();
        try {
            await dispatch.WaitAsync(Limit);
        } catch (OperationCanceledException) when (host.IsCancellationRequested && dispatch.IsCanceled) {
            // Host shutdown is the fallback when the tested cancellation did not release the body.
        }
    }

    private static async Task<SchemataJobExecution[]> RowsAsync(SchedulingFixture fixture) {
        await using var scope = fixture.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>()
            .ListAsync<SchemataJobExecution>(null).ToArrayAsync();
    }

    private sealed class WaitingJob(ConcurrentQueue<string> trace, Exception? tokenFailure = null) : IScheduledJob
    {
        internal const string Key = "jobs.waiting";
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
            var work = Task.Delay(Timeout.InfiniteTimeSpan, ct);
            using var registration = ct.Register(() => {
                trace.Enqueue("signal");
                if (tokenFailure is not null) throw tokenFailure;
            });
            Entered.SetResult();
            try {
                await work;
            } finally {
                Exited.SetResult();
            }
        }
    }

    private sealed class CancellationCommit(ConcurrentQueue<string> trace) : SaveChangesInterceptor
    {
        internal bool Armed { get; set; }
        internal bool Observed { get; private set; }
        internal Exception? Failure { get; init; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default) {
            if (!Armed || Observed || eventData.Context?.ChangeTracker.Entries<SchemataJobExecution>()
                    .Any(entry => entry.Entity.State == ExecutionState.Cancelled) != true) return ValueTask.FromResult(result);
            Observed = true;
            trace.Enqueue("commit");
            return Failure is { } failure ? ValueTask.FromException<int>(failure) : ValueTask.FromResult(result);
        }
    }
}
