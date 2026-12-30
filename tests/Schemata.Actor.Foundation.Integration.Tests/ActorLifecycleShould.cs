using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Actor.Foundation.Integration.Tests.Fixtures;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Actor.Skeleton;
using Schemata.Actor.Skeleton.Entities;
using Schemata.Dispatch;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

public class ActorLifecycleShould
{
    [Fact]
    public async Task Stop_CompletesAnAlreadyQueuedAsk_WhileAPriorTurnIsStillExecuting() {
        var (system, _, root) = ActorSystemFactory.Create();
        var gate            = new ManualGate();
        var actor           = await system.SpawnAsync(new("gated", "a"), new(typeof(GatedActor), [gate]));

        // Deterministically get the first turn into "still executing" before anything else
        // happens: gate.Started only completes once GatedActor.OnReceiveAsync has actually begun
        // and is blocked inside it.
        var executing = actor.AskAsync<GateAndWait, string>(root, new()).AsTask();
        await gate.Started.WaitAsync(TimeSpan.FromSeconds(30));

        // AskAsync is an async method that runs synchronously up to its first real suspension
        // point: WriteAsync on a bounded channel with free capacity (item #1 already dequeued,
        // and the default capacity is 1024) completes synchronously without yielding, so control
        // only returns to this caller once the write has actually happened - the wait for a reply
        // is what actually suspends. No sleep needed to "let the write land": by the time this
        // call returns, it already has.
        var queued = actor.AskAsync<Increment, int>(root, new()).AsTask();

        // StopAsync runs synchronously through its stop signal before its first suspension, so by
        // the time this call returns the mailbox writer is already completed: the queued item above
        // is accepted work the graceful drain must still execute.
        var stopping = system.StopAsync(new("gated", "a"));

        // Only now does the first turn get to finish - the loop cannot even look at the queued
        // item until this returns.
        gate.Release();

        // The turn that was already executing when the stop was requested runs to completion and
        // replies normally, and the graceful retirement drains the accepted Ask to completion too
        // instead of faulting it with "actor stopped".
        Assert.Equal("released", await executing.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(1, await queued.WaitAsync(TimeSpan.FromSeconds(10)));
        await stopping.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Stop_HoldsTheSlotUntilRetirementCompletes_SoGetAsyncNeverOverlapsActivations() {
        var (system, registry, root) = ActorSystemFactory.Create();
        var gate                   = new ManualGate();
        registry.Register("gated", new(typeof(GatedActor), [gate]));
        var actor = await system.SpawnAsync(new("gated", "overlap"), new(typeof(GatedActor), [gate]));

        var executing = actor.AskAsync<GateAndWait, string>(root, new()).AsTask();
        await gate.Started.WaitAsync(TimeSpan.FromSeconds(30));

        // The stop signal lands before the gated turn finishes; the retirement cannot complete
        // while that turn is still in flight.
        var stopping = system.StopAsync(new("gated", "overlap"));

        var duringRetirement = await system.GetAsync(new("gated", "overlap"));
        var waiting = duringRetirement.AskAsync<Increment, int>(root, new()).AsTask();
        Assert.False(waiting.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(() => actor.AskAsync<Increment, int>(root, new(), timeout: TimeSpan.FromMilliseconds(30)).AsTask());

        gate.Release();
        Assert.Equal("released", await executing.WaitAsync(TimeSpan.FromSeconds(30)));
        await stopping.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, await waiting.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(1, await actor.AskAsync<Increment, int>(root, new()));
    }

    [Fact]
    public async Task Stop_CompletesAnAlreadyQueuedTell_InsteadOfDroppingIt() {
        var (system, registry, root) = ActorSystemFactory.Create();
        var gate                   = new ManualGate();
        var received               = new List<string>();
        registry.Register("gated-recording", new(typeof(GatedTellRecordingActor), [gate, received]));
        var actor = await system.GetAsync(new("gated-recording", "a"));

        var executing = actor.AskAsync<GateAndWait, string>(root, new()).AsTask();
        await gate.Started.WaitAsync(TimeSpan.FromSeconds(30));

        // Accepted before the stop signal, so the graceful drain must deliver it.
        await actor.TellAsync(root, new RecordTell("queued-before-stop"));
        var stopping = system.StopAsync(new("gated-recording", "a"));

        gate.Release();
        Assert.Equal("released", await executing.WaitAsync(TimeSpan.FromSeconds(30)));
        await stopping.WaitAsync(TimeSpan.FromSeconds(30));

        // The drain finished before StopAsync returned, so the accepted Tell is recorded - the
        // stop never returned success while silently dropping it.
        Assert.Equal(["queued-before-stop"], received);
    }

    [Fact]
    public async Task OnStoppedAsync_Throwing_PropagatesToStopAsyncAwaiters() {
        var (system, registry, root) = ActorSystemFactory.Create();
        registry.Register("throwing-stop", new(typeof(ThrowingStopActor)));
        var id = new ActorId("throwing-stop", "a");

        await system.GetAsync(id);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => system.StopAsync(id));
        Assert.Equal(ThrowingStopActor.Message, ex.Message);
    }

    [Fact]
    public async Task GetAsync_WhenTwoCallsGenuinelyOverlapDuringConstruction_ConstructsExactlyOneInstance() {
        await using var root = new ServiceCollection().AddSchemataActor().BuildServiceProvider();
        var registry = root.GetRequiredService<IActorRegistry>();
        var gate = new ConstructionGate();
        var counter = new SharedCounter();
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captures = 0;
        var context = new MessageContext(new Dictionary<string, string?>());
        var system = new InProcessActorSystem<SchemataActor>(root, registry,
            root.GetRequiredService<IMessageExecutionScopeFactory>(),
            root.GetRequiredService<IOptions<SchemataActorOptions>>(),
            capture: () => {
                if (Interlocked.Increment(ref captures) == 2) secondEntered.SetResult();
                return ValueTask.FromResult(context);
            });
        registry.Register("gated-construction", new(typeof(GatedConstructionActor), [gate, counter]));
        var id = new ActorId("gated-construction", "a");

        var deadline = TimeSpan.FromSeconds(10);
        var first = Task.Run(() => system.GetAsync(id));
        var second = Task.Run(async () => {
            await gate.Entered.WaitAsync(deadline);
            return await system.GetAsync(id);
        });
        try {
            await secondEntered.Task.WaitAsync(deadline);
            Assert.False(second.IsCompleted);
        } finally {
            gate.Release();
            await Task.WhenAll(first, second).WaitAsync(deadline);
        }

        var firstRef  = await first;
        var secondRef = await second;
        var instance = await firstRef.AskAsync<WhoAmI, Guid>(root, new(), timeout: deadline);
        Assert.Equal(instance, await secondRef.AskAsync<WhoAmI, Guid>(root, new(), timeout: deadline));
        Assert.Equal(1, counter.Count);
        await system.StopAsync(id).WaitAsync(deadline);
    }

    [Fact]
    public async Task GetAsync_AfterAConstructionFailure_EvictsTheEntry_SoALaterCallCanRetry() {
        var (system, registry, root) = ActorSystemFactory.Create();
        var gate                   = new FlakyConstructionGate { ShouldThrow = true };
        registry.Register("flaky", new(typeof(FlakyConstructionActor), [gate]));
        var id = new ActorId("flaky", "a");

        await Assert.ThrowsAsync<InvalidOperationException>(() => system.GetAsync(id));

        gate.ShouldThrow = false;
        var actor    = await system.GetAsync(id);
        var response = await actor.AskAsync<WhoAmI, Guid>(root, new());

        Assert.NotEqual(Guid.Empty, response);
    }

    [Fact]
    public async Task SpawnAsync_AfterAConstructionFailure_EvictsTheEntry_SoALaterCallCanRetry() {
        var (system, _, root) = ActorSystemFactory.Create();
        var gate            = new FlakyConstructionGate { ShouldThrow = true };
        var id              = new ActorId("flaky", "b");

        await Assert.ThrowsAsync<InvalidOperationException>(() => system.SpawnAsync(id, new(typeof(FlakyConstructionActor), [gate])));

        gate.ShouldThrow = false;
        var actor    = await system.SpawnAsync(id, new(typeof(FlakyConstructionActor), [gate]));
        var response = await actor.AskAsync<WhoAmI, Guid>(root, new());

        Assert.NotEqual(Guid.Empty, response);
    }

    [Fact]
    public async Task Failed_Anonymous_Startup_Releases_Its_Identity_Slot() {
        var (system, _, services) = ActorSystemFactory.Create();
        var recorder = new LifecycleRecorder();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var props = new Props(typeof(FailingStartActor), [recorder, release]);
        var child = system.SpawnUnregistered(props, services);
        var activation = await system.ResolveForSendAsync(services, child.Id, props, default);
        release.SetResult(true);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => activation.Completion.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal("startup failed", failure.Message);
        var absent = await Assert.ThrowsAsync<InvalidOperationException>(() => system.GetAsync(child.Id));
        Assert.Contains("No actor type is registered", absent.Message);
    }



    [Fact]
    public async Task OnStoppedAsync_IsInvokedExactlyOnce_OnExplicitStop() {
        var notifications = new StopNotifications();
        var (system, registry, root) = ActorSystemFactory.Create();
        registry.Register("stop-notify", new(typeof(StopNotifyingActor), [notifications]));
        var id = new ActorId("stop-notify", "explicit");

        await system.GetAsync(id);
        await system.StopAsync(id);

        Assert.Equal(1, notifications.Count);
    }

    [Fact]
    public async Task OnStoppedAsync_IsInvokedExactlyOnce_WhenSupervisionStopsTheActor() {
        var notifications = new StopNotifications();
        var (system, _, root) = ActorSystemFactory.Create();
        var props = new Props(typeof(StopNotifyingActor), [notifications]);
        var actor = await system.SpawnAsync(new("stop-notify", "supervised"), props);
        var activation = await system.ResolveForSendAsync(root, actor.Id, props, default);

        await Assert.ThrowsAsync<InvalidOperationException>(() => actor.AskAsync<Fail, string>(root, new("boom")).AsTask());

        await activation.StopAsync();

        Assert.Equal(1, notifications.Count);
    }
}
