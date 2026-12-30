using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Flow.Skeleton;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Flow.Foundation;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

using Schemata.Tests.Shared;

namespace Schemata.Flow.Foundation.Integration.Tests;

public class FlowRunnerPayloadShould
{
    [Fact]
    public async Task Correlate_Binds_Payload_Case_Insensitively() {
        var definition = new PayloadProcess();
        definition.Messages.Add(new Message<GreetPayload> { Name = "Greet" });

        var registration = new ProcessRegistration {
            Name                = "greet-process",
            Engine              = FlowConstants.Engines.StateMachine,
            Definition          = definition,
        };

        object? captured = null;
        var engine = new Mock<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>>();
        engine.Setup(e => e.FindTriggerTargetsAsync(
                  It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                  It.IsAny<IReadOnlyList<SchemataProcessToken>>(), It.IsAny<FlowExecutionContext>(),
                  It.IsAny<IEventDefinition>(), It.IsAny<CancellationToken>()))
              .Returns(new ValueTask<IReadOnlyList<FlowTriggerTarget>>(
                  [new("processes/p1/tokens/t1", "greet", definition.Messages.Single())]));
        engine.Setup(e => e.TriggerAsync(
                  It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                  It.IsAny<IReadOnlyList<SchemataProcessToken>>(), It.IsAny<FlowExecutionContext>(),
                  It.IsAny<IEventDefinition>(), It.IsAny<IReadOnlyList<(FlowTriggerTarget, object?)>>(), It.IsAny<CancellationToken>()))
              .Returns((ProcessDefinition d, SchemataProcess p, IReadOnlyList<SchemataProcessToken> t, FlowExecutionContext c,
                        IEventDefinition trigger, IReadOnlyList<(FlowTriggerTarget Target, object? Payload)> deliveries, CancellationToken ct) => {
                  captured = Assert.Single(deliveries).Payload;
                  return new(new ProcessSnapshot { Process = p, Tokens = [], Transitions = [] });
              });

        var registry = new Mock<IProcessRegistry>();
        registry.Setup(r => r.GetRegistration("greet-process", "1")).Returns(registration);

        var process = new SchemataProcess {
            Name = "p1", CanonicalName = "processes/p1", DefinitionName = "greet-process", DefinitionVersion = "1",
        };
        var processes = Repository(process);
        var tokens    = Repository<SchemataProcessToken>();
        var transitions = Repository<SchemataProcessTransition>();
        var sources     = Repository<SchemataProcessSource>();
        var compensations = Repository<SchemataProcessCompensation>();
        processes.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(Mock.Of<IUnitOfWork>());

        var collection = new ServiceCollection()
                        .AddLogging()
                        .AddSchemataJsonSerializer(options => options.PropertyNameCaseInsensitive = true)
                        .AddScoped(typeof(IResourceMutation<>), typeof(ResourceMutation<>))
                        .AddSingleton(registry.Object)
                        .AddSingleton<IOptions<SchemataFlowOptions>>(Options.Create(new SchemataFlowOptions()))
                        .AddSingleton(processes.Object)
                        .AddSingleton(tokens.Object)
                        .AddSingleton(transitions.Object)
                        .AddSingleton(sources.Object)
                        .AddSingleton(compensations.Object)
                        .AddKeyedSingleton<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>>(
                            FlowConstants.Engines.StateMachine, engine.Object);
        collection.AddSchemataFlow();
        var services = collection.BuildServiceProvider();

        var runner = services.GetRequiredService<FlowRunner<SchemataProcess, SchemataProcessToken>>();

        await runner.CorrelateAsync(process, "Greet", """{"gReEtInG":"hello","cOuNt":3}""", null, null, CancellationToken.None);

        var value = Assert.IsType<GreetPayload>(captured);
        Assert.Equal("hello", value.Greeting);
        Assert.Equal(3, value.Count);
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

    private sealed class PayloadProcess : ProcessDefinition;

    public sealed class GreetPayload
    {
        public string? Greeting { get; set; }

        public int Count { get; set; }
    }
}
