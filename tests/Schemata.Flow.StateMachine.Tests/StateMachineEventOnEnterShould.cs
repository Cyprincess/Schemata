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

using Schemata.Flow.Skeleton.Builders;

public sealed class StateMachineEventOnEnterShould
{
    [Trait("Layer", "Unit")]
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DSL_Entry_And_Leave_Bodies_Receive_Operation_Cancellation(bool leave) {
        using var cancellation = new CancellationTokenSource();
        var definition = new CancellationProcess(cancellation, leave);
        var engine = new StateMachineEngine();
        var process = new SchemataProcess { Name = "cancel", CanonicalName = "processes/cancel" };
        var context = Context();
        var started = await engine.StartAsync(definition, process, context);
        Func<Task> operation;
        if (leave) {
            operation = () => engine.AdvanceAsync(definition, process, started.Tokens, context, null, cancellation.Token).AsTask();
        } else {
            var waiting = await engine.AdvanceAsync(definition, process, started.Tokens, context);
            operation = () => engine.DeliverAsync(definition, process, waiting.Tokens, context, definition.Pay, null, cancellation.Token).AsTask();
        }
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(operation);
        Assert.True(definition.Invoked);
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.NotEqual("Completed", process.State);
    }

    [Fact]
    public async Task Run_End_Event_OnEnter_Before_Completion() {
        var log        = new List<string>();
        var definition = new EndEnterProcess(log);
        var engine     = new StateMachineEngine();
        var process    = new SchemataProcess { Name = "p1", CanonicalName = "processes/p1" };
        var context    = Context();

        var started = await engine.StartAsync(definition, process, context);
        Assert.Empty(log);

        var advanced = await engine.AdvanceAsync(definition, process, started.Tokens, context);

        Assert.Equal(["end"], log);
        Assert.Equal("Completed", advanced.Tokens[0].State);
    }

    [Fact]
    public async Task Run_Catch_OnEnter_When_Catch_Fires_But_Not_On_Query() {
        var log        = new List<string>();
        var definition = new CatchEnterProcess(log);
        var engine     = new StateMachineEngine();
        var process    = new SchemataProcess { Name = "p1", CanonicalName = "processes/p1" };
        var context    = Context();

        var started = await engine.StartAsync(definition, process, context);
        Assert.Empty(log);

        var waiting = await engine.AdvanceAsync(definition, process, started.Tokens, context);

        var targets = await engine.FindTriggerTargetsAsync(definition, process, waiting.Tokens, context, definition.Pay);
        Assert.NotEmpty(targets);
        Assert.Empty(log);

        await engine.TriggerAsync(definition, process, waiting.Tokens, context, definition.Pay, [(Assert.Single(targets), null)]);
        Assert.Equal(["catch"], log);
    }

    private static FlowExecutionContext Context() {
        return FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), new ServiceCollection().BuildServiceProvider());
    }

    private sealed class CancellationProcess : ProcessDefinition
    {
        public CancellationProcess(CancellationTokenSource cancellation, bool leave) {
            this.Start().Go(Work);
            if (leave) {
                this.During(Work).OnLeave((_, ct) => {
                    Invoked = true;
                    cancellation.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return ValueTask.CompletedTask;
                }).Go(Done);
            } else {
                this.During(Work).Await(this.On(Pay).OnEnter((_, ct) => {
                    Invoked = true;
                    cancellation.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return ValueTask.CompletedTask;
                }).Go(Done));
            }
            this.During(Done).End();
        }
        public bool Invoked { get; private set; }
        public UserTask Work { get; init; } = null!;
        public UserTask Done { get; init; } = null!;
        public Message Pay { get; init; } = null!;
    }
}
