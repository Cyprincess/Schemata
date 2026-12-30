using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.StateMachine;
using Xunit;

using Schemata.Tests.Shared;

namespace Schemata.Flow.StateMachine.Tests;

public class StateMachineExecutionShould
{
    [Fact]
    public async Task Reach_Work_Without_Replaying_An_Effect_Marked_Completed() {
        var start = new StartEvent { Name = "Start" };
        var enter = new ProcedureTask { Name = "Enter_Work",
            Body = (_, _) => throw new InvalidOperationException("The completed effect must not execute again.") };
        var work = new UserTask { Name = "Work" };
        var end = new EndEvent { Name = "End" };
        var definition = new ProcessDefinition {
            Elements = { start, enter, work, end },
            Flows = {
                new() { Source = start, Target = enter },
                new() { Source = enter, Target = work },
                new() { Source = work, Target = end },
            },
        };
        var recorder = new Mock<IFlowEffectRecorder>(MockBehavior.Strict);
        recorder.Setup(value => value.RecordIntentAsync(
                    It.Is<FlowEffectIntent>(intent => intent.Task == "Enter_Work" && intent.RequestId.EndsWith("/effects/0", StringComparison.Ordinal)),
                    It.IsAny<IUnitOfWork>(), CancellationToken.None))
                .Returns((FlowEffectIntent intent, IUnitOfWork _, CancellationToken _) => ValueTask.FromResult(new FlowEffectIntent {
                    RequestId = intent.RequestId, Process = intent.Process, Token = intent.Token, Task = intent.Task,
                    State = FlowEffectState.Completed,
                }));
        var services = new Mock<IServiceProvider>();
        services.Setup(value => value.GetService(typeof(IFlowEffectRecorder))).Returns(recorder.Object);
        var context = FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services.Object);

        var snapshot = await new StateMachineEngine().StartAsync(definition, new() { CanonicalName = "processes/p1" }, context);

        var token = Assert.Single(snapshot.Tokens);
        Assert.Equal(("Work", "Active"), (token.StateName, token.State));
        Assert.Equal("Work", Assert.Single(snapshot.Transitions).Posterior);
        recorder.Verify(value => value.RecordIntentAsync(
            It.IsAny<FlowEffectIntent>(), It.IsAny<IUnitOfWork>(), CancellationToken.None), Times.Once);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Probe_Does_Not_Run_The_Guard_And_Trigger_Evaluates_The_Actual_Payload_Once() {
        var signal = new Signal { Name = "ready" };
        var gateway = new EventBasedGateway { Name = "wait" };
        var caught = new FlowEvent { Name = "caught", Position = EventPosition.IntermediateCatch, Definition = signal };
        var end = new FlowEvent { Name = "end", Position = EventPosition.End };
        var payloads = new List<object?>();
        var definition = new ProcessDefinition {
            Name = "guarded-wait",
            Elements = { gateway, caught, end },
            Flows = {
                new() { Source = gateway, Target = caught },
                new() { Source = caught, Target = end, Condition = new LambdaConditionExpression {
                    Lambda = condition => {
                        payloads.Add(condition.Payload);
                        return new(condition.Payload is "accept");
                    },
                } },
            },
        };
        var process = new SchemataProcess { CanonicalName = "processes/p1", State = "Running" };
        var token = new SchemataProcessToken {
            CanonicalName = "processes/p1/tokens/t1", Process = "processes/p1", ScopeName = string.Empty,
            State = "Waiting", StateName = "wait", WaitingAtName = "wait",
        };
        using var services = new ServiceCollection().BuildServiceProvider();
        var context = FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services);
        var engine = new StateMachineEngine();

        var targets = await engine.FindTriggerTargetsAsync(definition, process, [token], context, signal);
        var target = Assert.Single(targets);
        Assert.Equal(("processes/p1/tokens/t1", "caught"), (target.TokenName, target.ElementName));
        Assert.Empty(payloads);
        var snapshot = await engine.TriggerAsync(definition, process, [token], context, signal, [(Assert.Single(targets), "accept")]);
        Assert.Equal("accept", Assert.Single(payloads));
        Assert.Equal("end", Assert.Single(snapshot.Transitions).Posterior);
        Assert.Equal("Completed", Assert.Single(snapshot.Tokens).State);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Advance_SingleFalseGuard_DoesNotTraverse() {
        var task = new NoneTask { Name = "task" };
        var end = new FlowEvent { Name = "end", Position = EventPosition.End };
        var definition = new ProcessDefinition { Name = "guard", Elements = { task, end }, Flows = {
            new() { Source = task, Target = end, Condition = new LambdaConditionExpression { Lambda = _ => new(false) } },
        } };
        var token = new SchemataProcessToken { CanonicalName = "processes/p1/tokens/t1", Process = "processes/p1", ScopeName = string.Empty, StateName = "task", State = "Active" };
        using var services = new ServiceCollection().BuildServiceProvider();
        var snapshot = await new StateMachineEngine().AdvanceAsync(definition, new() { Name = "p1", CanonicalName = "processes/p1" }, [token], FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services));

        Assert.Equal("task", token.StateName);
        Assert.Empty(snapshot.Transitions);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Trigger_Through_Catch_Chained_To_Another_Event_Gateway_Parks_At_The_Gateway() {
        // A catch feeding a second event-based gateway must park on that gateway: selecting one of
        // its outgoing catches up front would consume a branch before its trigger arrived.
        var start  = new FlowEvent { Name = "start", Position = EventPosition.Start };
        var g1     = new EventBasedGateway { Name = "g1" };
        var catchA = new FlowEvent { Name = "catch-a", Position = EventPosition.IntermediateCatch, Definition = new Message { Name = "a-msg" } };
        var route  = new ExclusiveGateway { Name = "route" };
        var g2     = new EventBasedGateway { Name = "g2" };
        var catchB = new FlowEvent { Name = "catch-b", Position = EventPosition.IntermediateCatch, Definition = new Message { Name = "b-msg" } };
        var catchC = new FlowEvent { Name = "catch-c", Position = EventPosition.IntermediateCatch, Definition = new Message { Name = "c-msg" } };
        var endB   = new FlowEvent { Name = "end-b", Position = EventPosition.End };
        var endC   = new FlowEvent { Name = "end-c", Position = EventPosition.End };
        var definition = new ProcessDefinition {
            Name = "chained-gateways",
            Elements = { start, g1, catchA, route, g2, catchB, catchC, endB, endC },
            Flows = {
                new() { Source = start,   Target = g1 },
                new() { Source = g1,      Target = catchA },
                new() { Source = catchA,  Target = route },
                new() { Source = route,   Target = g2 },
                new() { Source = g2,      Target = catchB },
                new() { Source = g2,      Target = catchC },
                new() { Source = catchB,  Target = endB },
                new() { Source = catchC,  Target = endC },
            },
        };
        var process = new SchemataProcess { Name = "p1", CanonicalName = "processes/p1" };
        var engine  = new StateMachineEngine();

        var started = await engine.StartAsync(definition, process, FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), new ServiceCollection().BuildServiceProvider()));

        var first = await engine.DeliverAsync(
            definition, started.Process, started.Tokens,
            FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), new ServiceCollection().BuildServiceProvider()),
            catchA.Definition!, null);

        Assert.Equal("g2", first.Tokens[0].StateName);
        Assert.Equal("g2", first.Tokens[0].WaitingAtName);
        Assert.Equal("Waiting", first.Tokens[0].State);

        var second = await engine.DeliverAsync(
            definition, first.Process, first.Tokens,
            FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), new ServiceCollection().BuildServiceProvider()),
            catchC.Definition!, null);

        Assert.Equal("end-c", second.Tokens[0].StateName);
        Assert.Equal("Completed", second.Tokens[0].State);
        Assert.Equal("Completed", second.Process.State);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Trigger_Reports_An_Exclusive_Route_Cycle_Without_Moving_The_Waiting_Token() {
        var signal = new Signal { Name = "ready" };
        var waiting = new EventBasedGateway { Name = "wait" };
        var caught = new FlowEvent { Name = "caught", Position = EventPosition.IntermediateCatch, Definition = signal };
        var first = new ExclusiveGateway { Name = "first" };
        var second = new ExclusiveGateway { Name = "second" };
        var definition = new ProcessDefinition {
            Elements = { waiting, caught, first, second },
            Flows = {
                new() { Source = waiting, Target = caught },
                new() { Source = caught, Target = first },
                new() { Source = first, Target = second },
                new() { Source = second, Target = first },
            },
        };
        var process = new SchemataProcess { CanonicalName = "processes/p1", State = "Waiting" };
        var token = new SchemataProcessToken {
            CanonicalName = "processes/p1/tokens/t1", Process = "processes/p1", ScopeName = string.Empty,
            State = "Waiting", StateName = "wait", WaitingAtName = "wait",
        };
        using var services = new ServiceCollection().BuildServiceProvider();
        var context = FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services);

        var error = await Assert.ThrowsAsync<FailedPreconditionException>(() =>
            new StateMachineEngine().DeliverAsync(definition, process, [token], context, signal, null).AsTask());
        Assert.NotNull(error.Details);
        var reason = Assert.IsType<ErrorInfoDetail>(Assert.Single(error.Details));
        Assert.Equal(FlowResources.STATE_MACHINE_CYCLIC_AUTO_FLOW, reason.Reason);
        Assert.Equal("first", reason.Metadata?["name"]);
        Assert.Equal("Waiting", process.State);
        Assert.Equal("wait", token.WaitingAtName);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Advance_ExplicitDefault_DoesNotEvaluateItsGuard() {
        var task = new NoneTask { Name = "task" };
        var fallback = new NoneTask { Name = "fallback" };
        var selected = new NoneTask { Name = "selected" };
        var definition = new ProcessDefinition { Name = "default", Elements = { task, fallback, selected }, Flows = {
            new() { Source = task, Target = selected, IsDefault = true, Condition = new LambdaConditionExpression { Lambda = _ => throw new InvalidOperationException("default evaluated") } },
            new() { Source = task, Target = fallback },
        } };
        var token = new SchemataProcessToken { CanonicalName = "processes/p1/tokens/t1", Process = "processes/p1", ScopeName = string.Empty, StateName = "task", State = "Active" };
        using var services = new ServiceCollection().BuildServiceProvider();
        await new StateMachineEngine().AdvanceAsync(definition, new() { Name = "p1", CanonicalName = "processes/p1" }, [token], FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services));

        Assert.Equal("selected", token.StateName);
    }

    [Fact]
    public async Task Advance_Between_Effect_Tasks_And_Keep_Their_Request_Sequence() {
        var seen = new List<string?>();
        var definition = new ProcessDefinition { Name = "effects" };
        var first = new NoneTask { Name = "first" };
        var second = new NoneTask { Name = "second" };
        definition.Elements.AddRange([first, second]);
        definition.Start().Go(first);
        definition.During(first).OnEnter(Observe).Go(second);
        definition.During(second).OnEnter(Observe).End();
        using var services = new ServiceCollection().BuildServiceProvider();
        var work = FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services);
        var process = new SchemataProcess { CanonicalName = "processes/p1" };
        var engine = new StateMachineEngine();

        var started = await engine.StartAsync(definition, process, work);
        var token = Assert.Single(started.Tokens);
        Assert.Equal(("first", "Active"), (token.StateName, token.State));
        var advanced = await engine.AdvanceAsync(definition, process, started.Tokens, work);
        Assert.Equal("second", Assert.Single(advanced.Tokens).StateName);
        Assert.Equal([$"{token.CanonicalName}/effects/0", $"{token.CanonicalName}/effects/1"], seen);

        ValueTask Observe(FlowTaskContext context, CancellationToken _) {
            seen.Add(context.RequestId);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Execute_Procedure_Task_Writes_Multiple_Entities_In_Current_Unit_Of_Work() {
        var definition = new InventoryProcess();
        var uow = Mock.Of<IUnitOfWork>();
        var transactions = Repository<Transaction>();
        var stocks = Repository(new Stock { Name = "stock1", CanonicalName = "stocks/stock1", Quantity = 3 });
        var services = new ServiceCollection()
                      .AddSingleton(transactions.Object)
                      .AddSingleton(stocks.Object)
                      .BuildServiceProvider();
        var engine = new StateMachineEngine();
        var process = new SchemataProcess { Name = "p1", CanonicalName = "processes/p1" };

        var snapshot = await engine.StartAsync(definition, process, FlowTestCreation.Context(uow, services));

        Assert.Equal(definition.Reserve.Name, snapshot.Tokens[0].StateName);
        transactions.Verify(r => r.Join(uow), Times.Once);
        stocks.Verify(r => r.Join(uow), Times.Once);
        transactions.Verify(r => r.AddAsync(It.Is<Transaction>(t => t.CanonicalName == "transactions/tx1"), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
        stocks.Verify(r => r.UpdateAsync(It.Is<Stock>(s => s.Quantity == 2), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
    }

    private static Mock<IRepository<T>> Repository<T>(params T[] items)
        where T : class {
        var data = items.ToList();
        var repository = new Mock<IRepository<T>>();
        repository.Setup(r => r.AdviceContext).Returns(new AdviceContext(new ServiceCollection().BuildServiceProvider()));
        repository.Setup(r => r.Join(It.IsAny<IUnitOfWork>()));
        repository.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(Mock.Of<IUnitOfWork>());
        repository.Setup(r => r.AddAsync(It.IsAny<T>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                  .ReturnsAsync((T entity, CancellationToken _, MutationOptions _) => {
                      FlowTestCreation.Assign(entity);
                      data.Add(entity);
                      return MutationResult.Applied;
                  });
        repository.Setup(r => r.UpdateAsync(It.IsAny<T>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        repository.Setup(r => r.ListAsync<T>(It.IsAny<Func<IQueryable<T>, IQueryable<T>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<T>, IQueryable<T>> predicate, CancellationToken _, QueryOptions _) => Async(predicate(data.AsQueryable()).ToList()));
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<T>, IQueryable<T>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<T>, IQueryable<T>> predicate, CancellationToken _, QueryOptions _) => new(predicate(data.AsQueryable()).SingleOrDefault()));
        repository.Setup(r => r.FirstOrDefaultAsync(It.IsAny<Func<IQueryable<T>, IQueryable<T>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<T>, IQueryable<T>> predicate, CancellationToken _, QueryOptions _) => new(predicate(data.AsQueryable()).FirstOrDefault()));
        return repository;
    }

    private static async IAsyncEnumerable<T> Async<T>(IEnumerable<T> items) {
        foreach (var item in items) {
            yield return item;
        }

        await Task.CompletedTask;
    }

    private sealed class InventoryProcess : ProcessDefinition
    {
        public InventoryProcess() {
            this.Start().Go(Reserve);
            this.During(Reserve).OnEnter(async (ctx, ct) => {
                var transactions = ctx.Repository<Transaction>();
                var stocks = ctx.Repository<Stock>();
                var stock = await stocks.SingleOrDefaultAsync(q => q.Where(s => s.CanonicalName == "stocks/stock1"), ct);
                await transactions.AddAsync(new() { Name = "tx1", CanonicalName = "transactions/tx1" }, ct);
                stock!.Quantity--;
                await stocks.UpdateAsync(stock, ct);
            }).Go(Done);
            this.During(Done).End();
        }

        public UserTask Reserve { get; init; } = null!;

        public UserTask Done { get; init; } = null!;
    }

    public sealed class Stock : ICanonicalName
    {
        public int Quantity { get; set; }

        public string? Name { get; set; }

        public string? CanonicalName { get; set; }
    }

    public sealed class Transaction : ICanonicalName
    {
        public string? Name { get; set; }

        public string? CanonicalName { get; set; }
    }
}
