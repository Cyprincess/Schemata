using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Actor.Foundation.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

public class AskShould
{
    [Fact]
    public async Task Ask_ReturnsTheHandlersReply() {
        var (system, _, root) = ActorSystemFactory.Create();
        var actor           = await system.SpawnAsync(new("versatile", "a"), new(typeof(VersatileActor)));

        var response = await actor.AskAsync<Ping, string>(root, new("hub"));

        Assert.Equal("pong:hub", response);
    }

    [Fact]
    public async Task Ask_WithAnExplicitTimeout_ThrowsWhenTheHandlerIsSlower() {
        var (system, _, root) = ActorSystemFactory.Create();
        var actor           = await system.SpawnAsync(new("versatile", "b"), new(typeof(VersatileActor)));

        await Assert.ThrowsAsync<TimeoutException>(
            () => actor.AskAsync<SlowPing, string>(root, new(TimeSpan.FromSeconds(30)), timeout: TimeSpan.FromMilliseconds(50)).AsTask());
    }

    [Fact]
    public async Task Ask_WithNoTimeout_ThrowsWhenTheCallerCancels() {
        var (system, _, root) = ActorSystemFactory.Create();
        var       actor = await system.SpawnAsync(new("versatile", "c"), new(typeof(VersatileActor)));
        using var cts   = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => actor.AskAsync<SlowPing, string>(root, new(TimeSpan.FromSeconds(30)), ct: cts.Token).AsTask());
    }

    [Fact]
    public async Task Ask_WhenTheHandlerCompletesWithoutReplying_FaultsOnlyThatAsk() {
        var (system, _, root) = ActorSystemFactory.Create();
        var actor           = await system.SpawnAsync(new("versatile", "d"), new(typeof(VersatileActor)));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            actor.AskAsync<NoReply, string>(root, new(), timeout: TimeSpan.FromSeconds(5)).AsTask());
        Assert.Contains("completed the turn without replying", error.Message, StringComparison.Ordinal);
        Assert.Equal("pong:next", await actor.AskAsync<Ping, string>(root, new("next"), timeout: TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Ask_WhenTheHandlerThrows_ForwardsTheOriginalException() {
        var (system, _, root) = ActorSystemFactory.Create();
        var actor           = await system.SpawnAsync(new("versatile", "e"), new(typeof(VersatileActor)));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => actor.AskAsync<Fail, string>(root, new("boom")).AsTask());
        Assert.Equal("boom", ex.Message);
    }

    [Fact]
    public async Task Ask_WhenTheCallerGivesUpWhileTheTurnIsExecuting_PropagatesCancellationToTheHandler() {
        var (system, _, root) = ActorSystemFactory.Create();
        var       actor   = await system.SpawnAsync(new("cancel-observer", "a"), new(typeof(CancellationObservingActor)));
        var       entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source  = new CancellationTokenSource();
        var ask = actor.AskAsync<SlowPing, string>(root,
            new(TimeSpan.FromSeconds(3), entered), ct: source.Token).AsTask();

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ask);

        var observed = await actor.AskAsync<GetObservedCancellation, bool>(root, new());
        Assert.True(observed);
    }

    [Fact]
    public async Task Ask_WhenTheHandlerRepliesThenThrows_FaultsTheAskWithTheException_NotTheRecordedReply() {
        var (system, _, root) = ActorSystemFactory.Create();
        var actor           = await system.SpawnAsync(new("versatile", "f"), new(typeof(VersatileActor)));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => actor.AskAsync<ReplyThenThrow, string>(root, new("should-not-surface", "boom-after-reply")).AsTask());
        Assert.Equal("boom-after-reply", ex.Message);
    }
}
