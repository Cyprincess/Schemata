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
using Schemata.Abstractions.Exceptions;
using Schemata.Flow.Foundation;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Tests.Shared;
using Xunit;
using IFlowRuntime = Schemata.Flow.Skeleton.Runtime.IFlowRuntime<
    Schemata.Flow.Skeleton.Entities.SchemataProcess,
    Schemata.Flow.Skeleton.Entities.SchemataProcessToken,
    Schemata.Flow.Skeleton.Entities.SchemataProcessTransition>;

namespace Schemata.Flow.Foundation.Integration.Tests;

public class FlowRunnerIdempotencyShould
{
    [Fact]
    public async Task Reject_Live_Key_Conflict_Before_Engine_Work() {
        var live = new SchemataProcess {
            Name              = "p1",
            CanonicalName     = "processes/p1",
            DefinitionName    = "def",
            DefinitionVersion = "1",
            IdempotencyKey    = "key-1",
            State             = "Running",
        };
        var engine = Engine();
        var runner = Runner(out _, engine, live);

        await Assert.ThrowsAsync<AlreadyExistsException>(() => runner.StartAsync("def", new() { IdempotencyKey = "key-1" }).AsTask());

        engine.Verify(e => e.StartAsync(
                          It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                          It.IsAny<FlowExecutionContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Allow_Restart_When_Key_Matches_Terminal_Process() {
        var done = new SchemataProcess {
            Name              = "p1",
            CanonicalName     = "processes/p1",
            DefinitionName    = "def",
            DefinitionVersion = "1",
            IdempotencyKey    = "key-1",
            State             = "Completed",
        };
        var engine = Engine();
        var runner = Runner(out var processes, engine, done);

        var process = await runner.StartAsync("def", new() { IdempotencyKey = "key-1" });

        Assert.Equal("key-1", process.IdempotencyKey);
        Assert.NotEqual("processes/p1", process.CanonicalName);
        engine.Verify(e => e.StartAsync(
                          It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                          It.IsAny<FlowExecutionContext>(), It.IsAny<CancellationToken>()), Times.Once);
        processes.Verify(r => r.AddAsync(
                             It.Is<SchemataProcess>(p => p.IdempotencyKey == "key-1" && p.CanonicalName != "processes/p1"),
                             It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
    }

    [Fact]
    public async Task Skip_Idempotency_Check_When_Key_Is_Null() {
        var live = new SchemataProcess {
            Name              = "p1",
            CanonicalName     = "processes/p1",
            DefinitionName    = "def",
            DefinitionVersion = "1",
            IdempotencyKey    = "key-1",
            State             = "Running",
        };
        var engine = Engine();
        var runner = Runner(out var processes, engine, live);

        var process = await runner.StartAsync("def");

        Assert.Null(process.IdempotencyKey);
        engine.Verify(e => e.StartAsync(
                          It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                          It.IsAny<FlowExecutionContext>(), It.IsAny<CancellationToken>()), Times.Once);
        processes.Verify(r => r.AddAsync(
                             It.Is<SchemataProcess>(p => p.IdempotencyKey == null), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
    }

    private static Mock<IFlowRuntime> Engine() {
        var engine = new Mock<IFlowRuntime>();
        engine.Setup(e => e.StartAsync(
                  It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                  It.IsAny<FlowExecutionContext>(), It.IsAny<CancellationToken>()))
              .Returns((ProcessDefinition d, SchemataProcess p, FlowExecutionContext c, CancellationToken ct) =>
                  new(new ProcessSnapshot { Process = p, Tokens = [], Transitions = [] }));
        return engine;
    }

    private static FlowRunner Runner(
        out Mock<IRepository<SchemataProcess>> processes,
        Mock<IFlowRuntime>                    engine,
        params SchemataProcess[]              seeded
    ) {
        var registry = new Mock<IProcessRegistry>();
        registry.Setup(r => r.GetRegistration("def", "1"))
                .Returns(new ProcessRegistration {
                     Name          = "def",
                     Engine        = FlowConstants.Engines.StateMachine,
                     Definition    = new IdempotentProcess(),
                 });

        processes = Repository(seeded);
        var tokens      = Repository<SchemataProcessToken>();
        var transitions = Repository<SchemataProcessTransition>();
        var sources     = Repository<SchemataProcessSource>();
        var compensations = Repository<SchemataProcessCompensation>();
        processes.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(Mock.Of<IUnitOfWork>());

        var collection = new ServiceCollection()
                        .AddLogging()
                        .AddScoped(typeof(IResourceMutation<>), typeof(ResourceMutation<>))
                        .AddSingleton(registry.Object)
                        .AddSingleton<IOptions<SchemataFlowOptions>>(Options.Create(new SchemataFlowOptions()))
                        .AddSingleton(processes.Object)
                        .AddSingleton(tokens.Object)
                        .AddSingleton(transitions.Object)
                        .AddSingleton(sources.Object)
                        .AddSingleton(compensations.Object)
                        .AddKeyedSingleton<IFlowRuntime>(FlowConstants.Engines.StateMachine, engine.Object);
        collection.AddSchemataFlow();
        var services = collection.BuildServiceProvider();

        return services.GetRequiredService<FlowRunner>();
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

    private sealed class IdempotentProcess : ProcessDefinition;
}
