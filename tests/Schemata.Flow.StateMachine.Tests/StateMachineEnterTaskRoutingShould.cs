using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.Skeleton.Tests;
using Schemata.Tests.Shared;
using Xunit;

namespace Schemata.Flow.StateMachine.Tests;

public sealed class StateMachineEnterTaskRoutingShould
{
    [Fact]
    public async Task Run_Enter_Body_For_Edge_Declared_After_On_Enter() {
        var log        = new List<string>();
        var definition = new LateAwaitEdgeProcess(log);
        var engine     = new StateMachineEngine();
        var process    = new SchemataProcess { Name = "p1", CanonicalName = "processes/p1" };
        var context    = Context();

        var started = await engine.StartAsync(definition, process, context);
        var waiting = await engine.AdvanceAsync(definition, process, started.Tokens, context);
        var entered = await engine.DeliverAsync(definition, process, waiting.Tokens, context, definition.Go, null);

        Assert.Equal(["enter"], log);
        Assert.Equal(definition.Target.Name, entered.Tokens[0].StateName);
    }

    [Fact]
    public void Validator_Accepts_Normalized_Enter_Task_Routing() {
        var definition = new LateAwaitEdgeProcess([]);

        var ex = Record.Exception(() => StateMachineValidator.Validate(definition));

        Assert.Null(ex);
    }

    [Fact]
    public void Validator_Rejects_Direct_Edge_Bypassing_Enter_Task() {
        // Uses the early-order graph so Enter_Target stays reachable through the routed edge and
        // only the manually added bypass edge is at fault (reachability cannot catch it).
        var definition = new EarlyAwaitEdgeProcess([]);
        var catchEvent = definition.Elements.OfType<FlowEvent>()
                                   .Single(e => e.Position == EventPosition.IntermediateCatch);
        definition.Flows.Add(new() { Source = catchEvent, Target = definition.Target });

        var ex = Assert.Throws<FailedPreconditionException>(() => StateMachineValidator.Validate(definition));

        Assert.Contains("Enter_Target", ex.Message);
    }

    private static FlowExecutionContext Context() {
        return FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), new ServiceCollection().BuildServiceProvider());
    }
}
