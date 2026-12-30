using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Bpmn.Integration.Tests;

public sealed class BpmnSourcePayloadRoutingShould
{
    [Theory]
    [InlineData("paid", 42, "approved")]
    [InlineData("paid", 41, "rejected")]
    [InlineData("unpaid", 42, "rejected")]
    public async Task Message_Routes_By_Both_Bound_Source_And_Payload(string status, int payload, string branch) {
        var start = new StartEvent { Name = "start" };
        var gateway = new EventBasedGateway { Name = "await" };
        var message = new Message<int> { Name = "submitted" };
        var caught = new FlowEvent { Name = "caught", Position = EventPosition.IntermediateCatch, Definition = message };
        var decision = new ExclusiveGateway { Name = "decision" };
        var approved = new EndEvent { Name = "approved" };
        var rejected = new EndEvent { Name = "rejected" };
        var definition = new ProcessDefinition {
            Name = "payload-condition",
            Elements = { start, gateway, caught, decision, approved, rejected },
            Flows = {
                new() { Source = start, Target = gateway },
                new() { Source = gateway, Target = caught },
                new() { Source = caught, Target = decision },
                new() {
                    Source = decision,
                    Target = approved,
                    Condition = new SourcePayloadConditionExpression<Order, int>("order", (order, value) => order.State == "paid" && value == 42),
                },
                new() { Source = decision, Target = rejected, IsDefault = true },
            },
        };
        var process = new SchemataProcess { Name = "p1", CanonicalName = "processes/p1", DefinitionName = definition.Name };
        var order = new Order { Name = "o1", CanonicalName = "orders/o1", State = status };
        var bindings = new List<SchemataProcessSource>();
        using var services = new ServiceCollection().AddSingleton(ReadRows(bindings)).AddSingleton(ReadRows(new[] { order })).BuildServiceProvider();
        var context = Schemata.Tests.Shared.FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services);
        var engine = new BpmnEngine<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>();
        var started = await engine.StartAsync(definition, process, context);
        var token = Assert.Single(started.Tokens);
        bindings.Add(new() {
            Process = "processes/p1", Token = token.CanonicalName, Name = "order", Source = "orders/o1", SourceType = typeof(Order).FullName!,
        });

        var target = Assert.Single(await engine.FindTriggerTargetsAsync(definition, process, started.Tokens, context, message));
        var result = await engine.TriggerAsync(definition, process, started.Tokens, context, message, [(target, payload)]);

        Assert.Equal("Completed", result.Process.State);
        Assert.Equal((branch, "Completed"), (Assert.Single(result.Tokens).StateName, result.Tokens[0].State));
    }

    [Fact]
    public async Task Parallel_Completion_Uses_The_Finishing_Siblings_Bound_Source() {
        var start = new StartEvent { Name = "start" };
        var multi = new NoneTask {
            Name = "multi",
            LoopCharacteristics = new MultiInstanceLoopCharacteristics {
                LoopCardinality = new LambdaConditionExpression {
                    Lambda = context => { context.Bookkeeping["loopCardinality"] = 3; return new(true); },
                },
                CompletionCondition = new SourceConditionExpression<Order>("order", order => order.State == "stop"),
            },
        };
        var after = new NoneTask { Name = "after" };
        var end = new EndEvent { Name = "end" };
        var definition = new ProcessDefinition {
            Name = "parallel-source-condition", Elements = { start, multi, after, end },
            Flows = {
                new() { Source = start, Target = multi },
                new() { Source = multi, Target = after },
                new() { Source = after, Target = end },
            },
        };
        var process = new SchemataProcess { Name = "p1", CanonicalName = "processes/p1", DefinitionName = definition.Name };
        var orders = new List<Order>();
        var bindings = new List<SchemataProcessSource>();
        using var services = new ServiceCollection().AddSingleton(ReadRows(bindings)).AddSingleton(ReadRows(orders)).BuildServiceProvider();
        var context = Schemata.Tests.Shared.FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services);
        var engine = new BpmnEngine<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>();
        var snapshot = await engine.StartAsync(definition, process, context);
        var siblings = snapshot.Tokens.Where(token => token.Spawner is not null)
                               .OrderBy(token => token.Bookkeeping["loopCounter"]).ToArray();
        for (var i = 0; i < siblings.Length; i++) {
            var order = new Order { Name = $"o{i}", CanonicalName = $"orders/o{i}", State = i == 1 ? "stop" : "continue" };
            orders.Add(order);
            bindings.Add(new() {
                Process = process.CanonicalName!, Token = siblings[i].CanonicalName, Name = "order",
                Source = order.CanonicalName, SourceType = typeof(Order).FullName!,
            });
        }

        snapshot = await engine.AdvanceAsync(definition, process, snapshot.Tokens, context, siblings[0].CanonicalName);
        var parent = Assert.Single(snapshot.Tokens, token => token.Spawner is null);
        Assert.Equal(("Waiting", 1), (parent.State, parent.Bookkeeping["nrOfCompletedInstances"]));

        snapshot = await engine.AdvanceAsync(definition, process, snapshot.Tokens, context, siblings[1].CanonicalName);
        parent = Assert.Single(snapshot.Tokens, token => token.Spawner is null);
        Assert.Equal(("Active", "after", 2), (parent.State, parent.StateName, parent.Bookkeeping["nrOfCompletedInstances"]));
        var cancelled = Assert.Single(snapshot.Tokens, token => token.Spawner == parent.CanonicalName && token.State == "Cancelled");
        Assert.Equal(siblings[2].CanonicalName, cancelled.CanonicalName);
        Assert.Equal(cancelled.CanonicalName, Assert.Single(snapshot.Transitions, row => row.Kind == TransitionKind.Cancel).Token);
    }

    private static IRepository<TEntity> ReadRows<TEntity>(IEnumerable<TEntity> rows) where TEntity : class {
        var repository = new Mock<IRepository<TEntity>>();
        repository.Setup(value => value.SingleOrDefaultAsync(
                       It.IsAny<Func<IQueryable<TEntity>, IQueryable<TEntity>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<TEntity>, IQueryable<TEntity>> query, CancellationToken _, QueryOptions _) =>
                      new(query(rows.AsQueryable()).SingleOrDefault()));
        return repository.Object;
    }

    public sealed class Order : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public required string State { get; init; }
    }
}
