using System;
using System.Threading.Tasks;
using Schemata.Actor.Foundation.Integration.Tests.Fixtures;
using Schemata.Actor.Skeleton;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

public class SupervisionShould
{
    [Fact]
    public async Task OnFailedAsync_ReturningTrue_RestartsTheActor_AndTheNextMessageIsStillProcessed() {
        var (system, _, root) = ActorSystemFactory.Create();
        var actor           = await system.SpawnAsync(new("supervised", "restart"), new(typeof(SupervisedActor), [true]));

        Assert.Equal(1, await actor.AskAsync<Increment, int>(root, new()));
        var originalId = await actor.AskAsync<WhoAmI, Guid>(root, new());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => actor.AskAsync<Fail, string>(root, new("boom")).AsTask());
        Assert.Equal("boom", ex.Message);

        // The mailbox was not dropped: the same reference still answers the next message, and the
        // restarted (fresh) instance's counter starts back at 1.
        var count = await actor.AskAsync<Increment, int>(root, new());
        Assert.Equal(1, count);
        Assert.NotEqual(originalId, await actor.AskAsync<WhoAmI, Guid>(root, new()));
        await system.StopAsync(actor.Id);
    }

    [Fact]
    public async Task OnFailedAsync_ReturningFalse_StopsTheActor_AndAFreshInstanceIsSpawnedNext() {
        var (system, registry, root) = ActorSystemFactory.Create();
        await using var services = (Microsoft.Extensions.DependencyInjection.ServiceProvider)root;
        var gate = new ManualGate();
        var deadline = TimeSpan.FromSeconds(10);
        registry.Register("supervised", new(typeof(SupervisedActor), [false, gate]));
        var id = new ActorId("supervised", "stop");
        var actor = await system.GetAsync(id);
        var originalId = await actor.AskAsync<WhoAmI, Guid>(root, new(), timeout: deadline);
        var failing = actor.AskAsync<Fail, string>(root, new("die"), timeout: deadline).AsTask();
        Task<int> queued;
        try {
            await gate.Started.WaitAsync(deadline);
            queued = actor.AskAsync<Increment, int>(root, new(), timeout: deadline).AsTask();
        } finally {
            gate.Release();
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => failing);
        Assert.Equal("die", failure.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queued);
        await system.StopAsync(id).WaitAsync(deadline);

        var fresh = await system.GetAsync(id);
        Assert.NotEqual(originalId, await fresh.AskAsync<WhoAmI, Guid>(root, new(), timeout: deadline));
        Assert.Equal(1, await fresh.AskAsync<Increment, int>(root, new(), timeout: deadline));
        await system.StopAsync(id).WaitAsync(deadline);
    }

    [Fact]
    public async Task OnFailedAsync_ReturningTrue_DisposesEachReplacedInstance_ExactlyOnce_AfterItsReplacementStarts() {
        var tracker = new DisposalTracker();
        var (system, _, root) = ActorSystemFactory.Create();
        var id    = new ActorId("disposal", "restart");
        var actor = await system.SpawnAsync(id, new(typeof(DisposalTrackingActor), [tracker, true]));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => actor.AskAsync<Fail, string>(root, new("boom")).AsTask());
        Assert.Equal("boom", ex.Message);
        Assert.Equal(1, await actor.AskAsync<Increment, int>(root, new()));

        ex = await Assert.ThrowsAsync<InvalidOperationException>(() => actor.AskAsync<Fail, string>(root, new("boom")).AsTask());
        Assert.Equal(2, await actor.AskAsync<Increment, int>(root, new()));

        await system.StopAsync(id);

        Assert.Equal(
            ["Constructed[0]", "OnStarted[0]",
             "OnReceive[0]", "OnFailed[0]", "Constructed[1]", "OnStarted[1]", "Disposed[0]",
             "OnReceive[1]", "OnReceive[1]", "OnFailed[1]", "Constructed[2]", "OnStarted[2]", "Disposed[1]",
             "OnReceive[2]", "OnStopped[2]", "Disposed[2]"],
            tracker.Events);
    }

    [Fact]
    public async Task Restart_WhenTheReplacementFailsToStart_DisposesTheFailedCandidate_ExactlyOnce() {
        var tracker = new DisposalTracker();
        var (system, _, root) = ActorSystemFactory.Create();
        var id    = new ActorId("disposal", "failed-candidate");
        var actor = await system.SpawnAsync(id, new(typeof(DisposalTrackingActor), [tracker, true, true]));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => actor.AskAsync<Fail, string>(root, new("boom")).AsTask());
        Assert.Equal("boom", ex.Message);

        // Disposed[0] is the loop's terminal act, so every earlier event is already recorded.
        await tracker.WaitForAsync("Disposed[0]").WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(
            ["Constructed[0]", "OnStarted[0]", "OnReceive[0]", "OnFailed[0]",
             "Constructed[1]", "Disposed[1]",
             "OnStopped[0]", "Disposed[0]"],
            tracker.Events);
    }

    [Fact]
    public async Task Restart_WhenTheReplacedInstanceFailsToDispose_StillOwnsBothInstances_ExactlyOnceEach() {
        var tracker = new DisposalTracker();
        var (system, _, root) = ActorSystemFactory.Create();
        var id    = new ActorId("disposal", "throwing-dispose");
        var actor = await system.SpawnAsync(id, new(typeof(DisposalTrackingActor), [tracker, true, false, true]));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => actor.AskAsync<Fail, string>(root, new("boom")).AsTask());
        Assert.Equal("boom", ex.Message);

        await tracker.WaitForAsync("Disposed[1]").WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(
            ["Constructed[0]", "OnStarted[0]", "OnReceive[0]", "OnFailed[0]",
             "Constructed[1]", "OnStarted[1]", "Disposed[0]",
             "OnStopped[1]", "Disposed[1]"],
            tracker.Events);
    }
}
