using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Tests.Shared;
using Xunit;

namespace Schemata.Flow.StateMachine.Tests;

public sealed class StateMachineTriggerShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consume_Only_The_Timer_That_Matches_The_Firing(bool direct) {
        var a = Reminder("PT1H");
        var b = Reminder("PT2H");
        var definition = TimerWait(a, b, direct);
        using var services = new ServiceCollection().BuildServiceProvider();
        var context = FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services);
        var engine = new StateMachineEngine<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>();
        var process = new SchemataProcess { CanonicalName = "processes/reminder", DefinitionName = definition.Name };
        var waiting = await engine.StartAsync(definition, process, context);
        var token = Assert.Single(waiting.Tokens);
        var firing = Reminder("PT2H");
        var matches = await engine.FindTriggerTargetsAsync(definition, process, waiting.Tokens, context, firing);
        var selected = Assert.Single(matches);
        Assert.Equal("b", selected.ElementName);
        Assert.Same(b, selected.Definition);
        Assert.Equal(token.CanonicalName, selected.TokenName);
        if (direct) {
            Assert.Empty(await engine.FindTriggerTargetsAsync(definition, process, waiting.Tokens, context, a));
        } else {
            var sibling = Assert.Single(await engine.FindTriggerTargetsAsync(definition, process, waiting.Tokens, context, a));
            var before = (process.State, token.State, token.StateName, token.WaitingAtName);
            await Assert.ThrowsAsync<InvalidArgumentException>(() =>
                engine.TriggerAsync(definition, process, waiting.Tokens, context, firing, [(sibling, null)]).AsTask());
            Assert.Equal(before, (process.State, token.State, token.StateName, token.WaitingAtName));
        }

        var result = await engine.TriggerAsync(definition, process, waiting.Tokens, context, firing, [(selected, null)]);

        var moved = Assert.Single(result.Transitions);
        Assert.Equal(token.CanonicalName, moved.Token);
        Assert.Equal("end-b", moved.Posterior);
        Assert.Equal("Completed", Assert.Single(result.Tokens).State);
    }

    [Fact]
    public async Task Reject_Multiple_Matching_Catches_Without_Leaving_The_Wait() {
        var definition = TimerWait(Reminder("PT2H"), Reminder("PT2H"));
        using var services = new ServiceCollection().BuildServiceProvider();
        var context = FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services);
        var engine = new StateMachineEngine<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>();
        var process = new SchemataProcess { CanonicalName = "processes/reminder", DefinitionName = definition.Name };
        var waiting = await engine.StartAsync(definition, process, context);
        var token = Assert.Single(waiting.Tokens);
        var firing = Reminder("PT2H");
        var matches = await engine.FindTriggerTargetsAsync(definition, process, waiting.Tokens, context, firing);
        var before = (process.State, token.State, token.StateName, token.WaitingAtName);
        Assert.Equal(["a", "b"], matches.Select(target => target.ElementName).Order());

        await Assert.ThrowsAsync<InvalidArgumentException>(() =>
            engine.TriggerAsync(definition, process, waiting.Tokens, context, firing,
                matches.Select(target => (target, (object?)null)).ToArray()).AsTask());

        Assert.Equal(before, (process.State, token.State, token.StateName, token.WaitingAtName));
    }

    private static TimerDefinition Reminder(string duration) => new() {
        Name = "reminder", TimerType = TimerType.Duration, TimeExpression = duration,
    };

    private static ProcessDefinition TimerWait(TimerDefinition a, TimerDefinition b, bool direct = false) {
        var start = new StartEvent { Name = "start" };
        var gateway = new EventBasedGateway { Name = "wait" };
        var catchA = new FlowEvent { Name = "a", Position = EventPosition.IntermediateCatch, Definition = a };
        var catchB = new FlowEvent { Name = "b", Position = EventPosition.IntermediateCatch, Definition = b };
        var endA = new EndEvent { Name = "end-a" };
        var endB = new EndEvent { Name = "end-b" };
        return new() {
            Name = "reminder-flow",
            Elements = { start, gateway, catchA, catchB, endA, endB },
            Flows = {
                new() { Source = start, Target = direct ? catchB : gateway },
                new() { Source = gateway, Target = catchA },
                new() { Source = gateway, Target = catchB },
                new() { Source = catchA, Target = endA },
                new() { Source = catchB, Target = endB },
            },
        };
    }
}
