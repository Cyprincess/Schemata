using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Flow.Skeleton;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

using Schemata.Tests.Shared;

namespace Schemata.Flow.Foundation.Integration.Tests;

public class FlowRunnerPrincipalShould
{
    [Fact]
    public async Task Start_Exposes_Principal_To_Execution_Context_And_Catch_Handler() {
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var harness   = CreateHarness();

        await harness.Runner.StartAsync("principal-process", null, principal, CancellationToken.None);

        Assert.Same(principal, harness.CapturedExecution!.Principal);
        Assert.Same(principal, harness.CapturedContext!.Principal);
    }

    [Fact]
    public async Task RunEvent_Continuation_Carries_Null_Principal() {
        var harness = CreateHarness();

        await harness.Runner.RunEventAsync(
            "processes/p1",
            "processes/p1/tokens/t1",
            new TimerDefinition(),
            null,
            CancellationToken.None);

        Assert.Null(harness.CapturedExecution!.Principal);
        Assert.Null(harness.CapturedContext!.Principal);
    }

    private static Harness CreateHarness() {
        var definition = new PrincipalProcess();
        var registration = new ProcessRegistration {
            Name          = "principal-process",
            Engine        = FlowConstants.Engines.StateMachine,
            Definition    = definition,
        };

        var harness = new Harness();

        var engine = new Mock<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>>();
        engine.Setup(e => e.StartAsync(
                  It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                  It.IsAny<FlowExecutionContext>(), It.IsAny<CancellationToken>()))
              .Returns((ProcessDefinition _, SchemataProcess p, FlowExecutionContext ctx, CancellationToken _) => {
                  harness.CapturedExecution = ctx;
                  return new(Snapshot(p));
              });
        engine.Setup(e => e.FindTriggerTargetsAsync(
                  It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                  It.IsAny<IReadOnlyList<SchemataProcessToken>>(), It.IsAny<FlowExecutionContext>(),
                  It.IsAny<IEventDefinition>(), It.IsAny<CancellationToken>()))
              .Returns((ProcessDefinition _, SchemataProcess _, IReadOnlyList<SchemataProcessToken> _,
                        FlowExecutionContext _, IEventDefinition trigger, CancellationToken _) =>
                  new ValueTask<IReadOnlyList<FlowTriggerTarget>>([new("processes/p1/tokens/t1", "timer", trigger)]));
        engine.Setup(e => e.TriggerAsync(
                  It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                  It.IsAny<IReadOnlyList<SchemataProcessToken>>(), It.IsAny<FlowExecutionContext>(),
                  It.IsAny<IEventDefinition>(), It.IsAny<IReadOnlyList<(FlowTriggerTarget, object?)>>(), It.IsAny<CancellationToken>()))
              .Returns((ProcessDefinition _, SchemataProcess p, IReadOnlyList<SchemataProcessToken> _,
                        FlowExecutionContext ctx, IEventDefinition _, IReadOnlyList<(FlowTriggerTarget, object?)> _, CancellationToken _) => {
                  harness.CapturedExecution = ctx;
                  return new(Snapshot(p));
              });

        var registry = new Mock<IProcessRegistry>();
        registry.Setup(r => r.GetRegistration("principal-process", "1")).Returns(registration);

        var handler = new Mock<IFlowCatchHandler>();
        handler.Setup(h => h.ArmAsync(It.IsAny<FlowTransitionContext>(), It.IsAny<CancellationToken>()))
               .Returns((FlowTransitionContext context, CancellationToken _) => {
                   harness.CapturedContext = context;
                   return ValueTask.CompletedTask;
               });

        var existing = new SchemataProcess {
            Name              = "p1",
            CanonicalName     = "processes/p1",
            DefinitionName    = "principal-process",
            DefinitionVersion = "1",
        };

        var processes     = Repository(existing);
        var tokens        = Repository<SchemataProcessToken>();
        var transitions   = Repository<SchemataProcessTransition>();
        var sources       = Repository<SchemataProcessSource>();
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
                        .AddSingleton(handler.Object)
                        .AddKeyedSingleton<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>>(
                            FlowConstants.Engines.StateMachine, engine.Object);
        collection.AddSchemataFlow();
        var services = collection.BuildServiceProvider();

        harness.Runner = services.GetRequiredService<FlowRunner<SchemataProcess, SchemataProcessToken>>();
        return harness;
    }

    private static ProcessSnapshot Snapshot(SchemataProcess process) {
        var token = new SchemataProcessToken {
            Name          = "t1",
            CanonicalName = $"{process.CanonicalName}/tokens/t1",
            Process       = process.CanonicalName,
            State         = "Completed",
        };
        var transition = new SchemataProcessTransition {
            Process       = token.Process,
            Name          = "tr1",
            CanonicalName = $"{process.CanonicalName}/transitions/tr1",
            Token         = token.CanonicalName,
        };
        return new() { Process = process, Tokens = [token], Transitions = [transition] };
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

    private sealed class Harness
    {
        public FlowRunner<SchemataProcess, SchemataProcessToken> Runner { get; set; } = null!;

        public FlowExecutionContext? CapturedExecution { get; set; }

        public FlowTransitionContext? CapturedContext { get; set; }
    }

    private sealed class PrincipalProcess : ProcessDefinition;
}
