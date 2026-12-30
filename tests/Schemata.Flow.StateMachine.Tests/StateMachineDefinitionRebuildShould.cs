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

public sealed class StateMachineDefinitionRebuildShould
{
    [Fact]
    public async Task Advance_Persisted_Token_Against_Freshly_Rebuilt_Definition() {
        var engine  = new StateMachineEngine();
        var process = new SchemataProcess { Name = "p1", CanonicalName = "processes/p1" };

        var started = await engine.StartAsync(new ApprovalProcess(), process, Context());
        Assert.Equal("Review", started.Tokens[0].StateName);

        var rebuilt  = new ApprovalProcess();
        var advanced = await engine.AdvanceAsync(rebuilt, process, started.Tokens, Context());

        Assert.Equal("Await_Review", advanced.Tokens[0].WaitingAtName);
        Assert.Equal("Waiting", advanced.Tokens[0].State);
    }

    [Fact]
    public async Task Trigger_Waiting_Token_Against_Freshly_Rebuilt_Definition() {
        var engine  = new StateMachineEngine();
        var process = new SchemataProcess { Name = "p2", CanonicalName = "processes/p2" };

        var started = await engine.StartAsync(new ApprovalProcess(), process, Context());
        var waiting = await engine.AdvanceAsync(new ApprovalProcess(), process, started.Tokens, Context());

        var rebuilt   = new ApprovalProcess();
        var triggered = await engine.DeliverAsync(rebuilt, process, waiting.Tokens, Context(), rebuilt.Approved, null);

        Assert.Equal("Ship", triggered.Tokens[0].StateName);
        Assert.Equal("Active", triggered.Tokens[0].State);
    }

    private static FlowExecutionContext Context() {
        return FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), new ServiceCollection().BuildServiceProvider());
    }
}
