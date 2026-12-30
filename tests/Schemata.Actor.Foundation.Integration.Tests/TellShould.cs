using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Schemata.Actor.Foundation.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

public class TellShould
{
    [Fact]
    public async Task Tell_DeliversTheMessageToTheActor() {
        var (system, _, root) = ActorSystemFactory.Create();
        var actor           = await system.SpawnAsync(new("recorder", "a"), new(typeof(TellRecordingActor)));

        await actor.TellAsync(root, new RecordTell("hello"));

        var received = await actor.AskAsync<GetReceived, IReadOnlyList<string>>(root, new());
        Assert.Equal(["hello"], received);
    }

    [Fact]
    public async Task Tell_ReturnsWithoutWaitingForTheHandlerToFinish() {
        var (system, _, root) = ActorSystemFactory.Create();
        var gate           = new ManualGate();
        var actor          = await system.SpawnAsync(new("gated", "a"), new(typeof(GatedActor), [gate]));

        var deadline = TimeSpan.FromSeconds(10);
        var accepted = actor.TellAsync(root, new GateAndWait()).AsTask();
        try {
            await gate.Started.WaitAsync(deadline);
            await accepted.WaitAsync(deadline);
            Assert.False(gate.TurnCompleted.IsCompleted);
        } finally {
            gate.Release();
            await system.StopAsync(actor.Id).WaitAsync(deadline);
        }

        await gate.TurnCompleted.WaitAsync(deadline);
    }

    [Fact]
    public async Task Tell_Drains_The_Queued_Sequence_Before_The_Subsequent_Ask() {
        var (system, _, root) = ActorSystemFactory.Create();
        var actor           = await system.SpawnAsync(new("recorder", "b"), new(typeof(TellRecordingActor)));

        for (var i = 0; i < 50; i++) {
            await actor.TellAsync(root, new RecordTell($"m{i}"));
        }

        var received = await actor.AskAsync<GetReceived, IReadOnlyList<string>>(root, new());
        Assert.Equal(Enumerable.Range(0, 50).Select(i => $"m{i}"), received);
    }
}
