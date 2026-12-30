using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Advisors;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Services;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public partial class JobExecutionDispatcherShould
{
    [Fact]
    public async Task Failed_Dispatch_Pass_Waits_For_Interval_Before_Next_Pass() {
        var timers = new List<(TimerCallback Callback, object? State)>();
        var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new Mock<TimeProvider>();
        clock.Setup(t => t.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
            .Returns<TimerCallback, object?, TimeSpan, TimeSpan>((callback, state, _, _) => {
                timers.Add((callback, state)); armed.TrySetResult(); return Mock.Of<ITimer>();
            });
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        var calls = 0;
        store.Setup(s => s.FailOrphanedRunningAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(() => {
                if (Interlocked.Increment(ref calls) == 2) second.TrySetResult();
                return Task.FromException(new InvalidOperationException("store unavailable"));
            });
        await using var services = new ServiceCollection().AddSingleton(store.Object)
                                                          .AddSingleton<IActiveExecutionRegistry>(new ActiveExecutionRegistry())
                                                          .BuildServiceProvider();
        using var dispatcher = new JobExecutionDispatcher<SchemataJob, SchemataJobExecution>(services, time: clock.Object);
        await dispatcher.StartAsync(CancellationToken.None);
        await armed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, Volatile.Read(ref calls));
        var timer = Assert.Single(timers);
        timer.Callback(timer.State);
        await second.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Lost_Ownership_During_Advisor_Setup_Prevents_Body_Entry() {
        var row = new SchemataJobExecution { Uid = Guid.NewGuid(), JobKey = "setup", State = ExecutionState.Pending };
        var callbacks = new List<(TimerCallback Callback, object? State, TimeSpan Due)>();
        var clock = new Mock<TimeProvider>();
        clock.Setup(t => t.GetUtcNow()).Returns(DateTimeOffset.UnixEpoch);
        clock.Setup(t => t.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
            .Returns<TimerCallback, object?, TimeSpan, TimeSpan>((callback, state, due, _) => {
                callbacks.Add((callback, state, due)); return Mock.Of<ITimer>();
            });
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        store.Setup(s => s.ListDueAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<(DateTime StartTime, Guid Uid)?>(), It.IsAny<CancellationToken>())).Returns(() => ToAsync([row]));
        store.Setup(s => s.TryClaimAsync(row, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns((SchemataJobExecution execution, DateTime expiry, CancellationToken _) => {
                execution.State = ExecutionState.Running; execution.LeaseExpireTime = expiry; return Task.FromResult(true);
            });
        store.Setup(s => s.TryRenewLeaseAsync(row, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        store.Setup(s => s.IsClaimCurrentAsync(row, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new Mock<IJobExecutionAdvisor>();
        gate.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<JobContext>(), It.IsAny<CancellationToken>()))
            .Returns(async (AdviceContext _, JobContext _, CancellationToken token) => {
                entered.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); return AdviseResult.Continue;
            });
        var job = new TrackingJob();
        var registry = new DefaultScheduledJobRegistry();
        registry.Register<TrackingJob>("setup");
        await using var services = new ServiceCollection().AddSingleton(store.Object).AddSingleton<IScheduledJobRegistry>(registry)
            .AddSingleton(job).AddSingleton(gate.Object).AddSingleton<IRepository<SchemataJob>>(EmptyJobRepository())
            .AddSchemataScheduling().Configure<SchemataSchedulingOptions>(o => o.ExecutionLease = TimeSpan.FromSeconds(10))
            .BuildServiceProvider();
        using var dispatcher = new JobExecutionDispatcher<SchemataJob, SchemataJobExecution>(services, time: clock.Object);
        using var host = new CancellationTokenSource();
        var work = dispatcher.DispatchPendingAsync(host.Token);
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var renewal = Assert.Single(callbacks, value => value.Due == TimeSpan.FromSeconds(5));
            renewal.Callback(renewal.State);
            await work.WaitAsync(TimeSpan.FromSeconds(5));
        } finally {
            if (!work.IsCompleted) await host.CancelAsync();
        }
        Assert.False(job.Ran);
        Assert.Equal(ExecutionState.Running, row.State);
        store.Verify(s => s.TrySettleAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>(), It.IsAny<Action?>()), Times.Never);
    }

    [Fact]
    public async Task Cancellation_Between_Claim_Commit_And_Local_Registration_Prevents_The_Body() {
        var row = new SchemataJobExecution { Uid = Guid.NewGuid(), JobKey = "race", State = ExecutionState.Pending };
        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returnClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = new ActiveExecutionRegistry();
        var persistedStamp = Guid.NewGuid();
        var persistedState = ExecutionState.Pending;
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        store.Setup(s => s.ListDueAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<(DateTime StartTime, Guid Uid)?>(), It.IsAny<CancellationToken>()))
             .Returns(() => ToAsync([row]));
        store.Setup(s => s.TryClaimAsync(row, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
             .Returns(async (SchemataJobExecution execution, DateTime expiry, CancellationToken _) => {
                 execution.Timestamp = persistedStamp;
                 execution.State = persistedState = ExecutionState.Running;
                 execution.LeaseExpireTime = expiry;
                 claimed.SetResult();
                 await returnClaim.Task;
                 return true;
             });
        store.Setup(s => s.IsClaimCurrentAsync(row, It.IsAny<CancellationToken>()))
             .Returns(() => Task.FromResult(persistedState == ExecutionState.Running && row.Timestamp == persistedStamp));
        var registry = new DefaultScheduledJobRegistry();
        registry.Register<TrackingJob>("race");
        var job = new TrackingJob();
        await using var services = new ServiceCollection().AddSchemataScheduling()
            .AddSingleton<IActiveExecutionRegistry>(active).AddSingleton(store.Object)
            .AddSingleton<IScheduledJobRegistry>(registry).AddSingleton(job)
            .AddSingleton<IRepository<SchemataJob>>(EmptyJobRepository()).BuildServiceProvider();

        var pass = services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
                           .DispatchPendingAsync(default);
        try {
            await claimed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(active.Cancel(row.Uid.ToString("n")));
            persistedState = ExecutionState.Cancelled;
            persistedStamp = Guid.NewGuid();
        } finally {
            returnClaim.TrySetResult();
        }

        await pass.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(job.Ran);
        Assert.False(active.Cancel(row.Uid.ToString("n")));
        store.Verify(s => s.TryRenewLeaseAsync(row, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
        store.Verify(s => s.TrySettleAsync(row, It.IsAny<CancellationToken>(), It.IsAny<Action?>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Coalesced_Burst_Scans_Each_Batch_And_Does_Not_Spin_When_Claims_Stall(bool productive) {
        var waits = 0;
        var clock = new Mock<TimeProvider>();
        clock.Setup(time => time.GetUtcNow()).Returns(DateTimeOffset.UnixEpoch);
        clock.SetupGet(time => time.TimestampFrequency).Returns(TimeSpan.TicksPerSecond);
        var poll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.Setup(time => time.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
             .Returns(() => {
                 if (Interlocked.Increment(ref waits) == 2) poll.TrySetResult();
                 return Mock.Of<ITimer>();
             });
        var first = new SchemataJobExecution { Uid = Guid.NewGuid() };
        var due = new System.Collections.Concurrent.ConcurrentDictionary<Guid, SchemataJobExecution>();
        due[first.Uid] = first;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        store.Setup(s => s.ListDueAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<(DateTime StartTime, Guid Uid)?>(), It.IsAny<CancellationToken>()))
             .Returns((DateTime _, int size, (DateTime StartTime, Guid Uid)? after, CancellationToken _) => {
                 Interlocked.Increment(ref reads);
                 return ToAsync(due.Values.Where(row => after is null || row.Uid.CompareTo(after.Value.Uid) > 0)
                     .OrderBy(row => row.Uid).Take(size).ToArray());
             });
        store.Setup(s => s.TrySettleAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>(), null))
             .Returns(async (SchemataJobExecution row, CancellationToken token, Action? onCommitted) => {
                 token.ThrowIfCancellationRequested();
                 if (row.Uid == first.Uid) {
                     entered.TrySetResult();
                     await proceed.Task;
                 } else if (!productive) {
                     return false;
                 }
                 var removed = due.TryRemove(row.Uid, out _);
                 if (due.IsEmpty) scheduled.TrySetResult();
                 return removed;
             });

        await using var services = new ServiceCollection().AddSingleton(store.Object)
            .AddSingleton<IActiveExecutionRegistry>(new ActiveExecutionRegistry()).AddDispatch().BuildServiceProvider();
        using var dispatcher = new JobExecutionDispatcher<SchemataJob, SchemataJobExecution>(services, time: clock.Object);
        await dispatcher.StartAsync(default);
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 250; i++) {
                var row = new SchemataJobExecution { Uid = Guid.NewGuid(), JobKey = productive ? null : "contested" };
                due[row.Uid] = row;
                dispatcher.NotifyPending();
            }
            proceed.TrySetResult();

            if (productive) {
                await scheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Empty(due);
                Assert.True(Volatile.Read(ref reads) >= 4);
            } else {
                await poll.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(250, due.Count);
                Assert.Equal(4, Volatile.Read(ref reads));
            }
        } finally {
            proceed.TrySetResult();
            await dispatcher.StopAsync(default);
        }
    }

    [Fact]
    public async Task Expired_Inline_Operations_Are_Swept_While_Full_Batches_Keep_Draining() {
        var clock = new Mock<TimeProvider>();
        long ticks = 0;
        clock.Setup(t => t.GetUtcNow()).Returns(() => DateTimeOffset.UnixEpoch.AddTicks(Interlocked.Read(ref ticks)));
        clock.Setup(t => t.GetTimestamp()).Returns(() => Interlocked.Read(ref ticks));
        clock.SetupGet(t => t.TimestampFrequency).Returns(TimeSpan.TicksPerSecond);

        var remaining = 250;
        var purgedDuringBacklog = false;
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        var inline = new SchemataJobExecution {
            State = ExecutionState.Running, LeaseExpireTime = DateTime.UnixEpoch.AddSeconds(30),
        };
        store.Setup(s => s.FailOrphanedRunningAsync(It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
             .Callback((DateTime now, CancellationToken _) => {
                 if (inline.State == ExecutionState.Running && inline.LeaseExpireTime <= now) {
                     purgedDuringBacklog = remaining > 0;
                     inline.State = ExecutionState.Failed;
                 }
             })
             .Returns(Task.CompletedTask);
        var backlog = Enumerable.Range(1, remaining).Select(i => new SchemataJobExecution {
            Uid = new Guid(i, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
        }).ToArray();
        store.Setup(s => s.ListDueAsync(It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<(DateTime StartTime, Guid Uid)?>(), It.IsAny<CancellationToken>()))
             .Returns((DateTime _, int size, (DateTime StartTime, Guid Uid)? after, CancellationToken _) =>
                 ToAsync(backlog.Where(row => after is null || row.Uid.CompareTo(after.Value.Uid) > 0).Take(size)));
        store.Setup(s => s.TrySettleAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<CancellationToken>(), null))
             .Returns(() => {
                 if (Interlocked.Decrement(ref remaining) == 149) Interlocked.Add(ref ticks, TimeSpan.FromSeconds(30).Ticks);
                 return Task.FromResult(true);
             });

        await using var services = new ServiceCollection().AddSingleton(store.Object)
            .AddSingleton<IActiveExecutionRegistry>(new ActiveExecutionRegistry()).AddDispatch().BuildServiceProvider();
        using var dispatcher = new JobExecutionDispatcher<SchemataJob, SchemataJobExecution>(services, time: clock.Object);
        await dispatcher.DispatchPendingAsync(default);

        Assert.Equal(ExecutionState.Failed, inline.State);
        Assert.True(purgedDuringBacklog);
        Assert.Equal(0, remaining);
    }

}
