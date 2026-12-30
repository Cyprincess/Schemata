using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Dispatch;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Tests;

public class JobExecutionLeaseShould
{
    [Fact]
    public async Task Confirmed_Renewal_Extends_Ownership_Beyond_Initial_Claim() {
        var now = DateTimeOffset.UnixEpoch;
        var callbacks = new List<(TimerCallback Callback, object? State)>();
        var clock = new Mock<TimeProvider>();
        clock.Setup(t => t.GetUtcNow()).Returns(() => now);
        clock.Setup(t => t.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
            .Returns<TimerCallback, object?, TimeSpan, TimeSpan>((callback, state, _, _) => {
                callbacks.Add((callback, state)); return Mock.Of<ITimer>();
            });
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expiryTimer = new Mock<ITimer>();
        expiryTimer.Setup(t => t.Change(It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>())).Callback(() => renewed.TrySetResult()).Returns(true);
        clock.Setup(t => t.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), TimeSpan.FromSeconds(10), It.IsAny<TimeSpan>()))
            .Returns(expiryTimer.Object);
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        store.Setup(s => s.TryRenewLeaseAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await using var services = new ServiceCollection().AddSingleton(store.Object).BuildServiceProvider();
        await using var lease = new JobExecutionLease<SchemataJob, SchemataJobExecution>(
            ScopeRunner(services), null,
            new() { Uid = Guid.NewGuid(), LeaseExpireTime = DateTime.UnixEpoch.AddSeconds(10) }, TimeSpan.FromSeconds(10), clock.Object, new ActiveExecutionRegistry(), CancellationToken.None);
        now = now.AddSeconds(6);
        var timer = Assert.Single(callbacks);
        timer.Callback(timer.State);
        await renewed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        now = now.AddSeconds(5);
        lease.ThrowIfOwnershipLost();
        Assert.False(lease.Token.IsCancellationRequested);
        Assert.True(await lease.TransitionAsync(_ => Task.FromResult(true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_Or_Faulting_Renewal_Stops_Owner_And_Prevents_Settlement(bool fault) {
        var now = DateTimeOffset.UnixEpoch;
        var callbacks = new List<(TimerCallback Callback, object? State, TimeSpan Due)>();
        var clock = new Mock<TimeProvider>();
        clock.Setup(t => t.GetUtcNow()).Returns(() => now);
        clock.Setup(t => t.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
            .Returns<TimerCallback, object?, TimeSpan, TimeSpan>((callback, state, due, _) => {
                callbacks.Add((callback, state, due));
                return Mock.Of<ITimer>();
            });
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        store.Setup(s => s.TryRenewLeaseAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(() => fault ? Task.FromException<bool>(new InvalidOperationException("renewal failed")) : Task.FromResult(false));
        await using var services = new ServiceCollection().AddSingleton(store.Object).BuildServiceProvider();
        var row = new SchemataJobExecution { Uid = Guid.NewGuid(), State = ExecutionState.Running,
            LeaseExpireTime = now.UtcDateTime.AddSeconds(10) };
        var running = new ActiveExecutionRegistry();
        var lease = new JobExecutionLease<SchemataJob, SchemataJobExecution>(
            ScopeRunner(services), null,
            row, TimeSpan.FromSeconds(10), clock.Object, running, CancellationToken.None);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lease.Token.Register(() => cancelled.TrySetResult());
        var renewalTimer = Assert.Single(callbacks, value => value.Due == TimeSpan.FromSeconds(5));
        renewalTimer.Callback(renewalTimer.State);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var applied = false;
        Assert.False(await lease.TransitionAsync(_ => { applied = true; return Task.FromResult(true); }));
        Assert.False(applied);
        if (fault) await Assert.ThrowsAsync<InvalidOperationException>(() => lease.DisposeAsync().AsTask());
        else await lease.DisposeAsync();
        Assert.False(running.TryRemove(row.Uid.ToString("n"), out _));
    }

    [Fact]
    public async Task Expiry_Cancels_Work_Even_While_Renewal_Is_Unconfirmed() {
        var callbacks = new List<(TimerCallback Callback, object? State, TimeSpan Due)>();
        var clock = new Mock<TimeProvider>();
        clock.Setup(t => t.GetUtcNow()).Returns(DateTimeOffset.UnixEpoch);
        clock.Setup(t => t.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
            .Returns<TimerCallback, object?, TimeSpan, TimeSpan>((callback, state, due, _) => {
                callbacks.Add((callback, state, due)); return Mock.Of<ITimer>();
            });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Mock<IJobExecutionStore<SchemataJob, SchemataJobExecution>>();
        store.Setup(s => s.TryRenewLeaseAsync(It.IsAny<SchemataJobExecution>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(async (SchemataJobExecution _, DateTime _, CancellationToken token) => {
                entered.SetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); return true;
            });
        await using var services = new ServiceCollection().AddSingleton(store.Object).BuildServiceProvider();
        await using var lease = new JobExecutionLease<SchemataJob, SchemataJobExecution>(
            ScopeRunner(services), null,
            new() { Uid = Guid.NewGuid(), LeaseExpireTime = DateTime.UnixEpoch.AddSeconds(10) }, TimeSpan.FromSeconds(10),
            clock.Object, new ActiveExecutionRegistry(), CancellationToken.None);
        var renewal = Assert.Single(callbacks, value => value.Due == TimeSpan.FromSeconds(5));
        renewal.Callback(renewal.State);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var expiry = Assert.Single(callbacks, value => value.Due == TimeSpan.FromSeconds(10));
        expiry.Callback(expiry.State);
        Assert.True(lease.Token.IsCancellationRequested);
        Assert.False(await lease.TransitionAsync(_ => Task.FromResult(true)));
    }

    private static IMessageExecutionScopeRunner ScopeRunner(IServiceProvider services) {
        var runner = new Mock<IMessageExecutionScopeRunner>();
        runner.Setup(r => r.RunAsync(It.IsAny<MessageContext?>(),
                It.IsAny<Func<IServiceProvider, CancellationToken, ValueTask<bool>>>(), It.IsAny<CancellationToken>()))
            .Returns((MessageContext? _, Func<IServiceProvider, CancellationToken, ValueTask<bool>> action, CancellationToken ct) =>
                action(services, ct));
        return runner.Object;
    }
}
