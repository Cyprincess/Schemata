using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation;
using Schemata.Flow.Skeleton;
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

/// <summary>
///     Characterization of <see cref="IFlowRunner.TerminateAsync" /> and
///     <see cref="IFlowRunner.CancelTokenAsync" />, the two facade methods no other test drove.
/// </summary>
public class FlowRunnerTerminationShould
{
    [Fact]
    public async Task Terminate_CancelsEveryToken_AndMarksTheProcessTerminated() {
        var harness = CreateHarness(
            Token("t1", "Waiting", "await-approval"),
            Token("t2", "Active"));

        var snapshot = await harness.Runner.TerminateAsync(harness.Process, null, CancellationToken.None);

        Assert.Equal("Terminated", snapshot.Process.State);
        Assert.All(snapshot.Tokens, t => Assert.Equal("Cancelled", t.State));
        Assert.All(snapshot.Tokens, t => Assert.Null(t.WaitingAtName));
    }

    [Fact]
    public async Task Terminate_RecordsOneTransitionPerToken() {
        var harness = CreateHarness(Token("t1", "Waiting"), Token("t2", "Active"));

        var snapshot = await harness.Runner.TerminateAsync(harness.Process, null, CancellationToken.None);

        Assert.Equal(["processes/p1/tokens/t1", "processes/p1/tokens/t2"],
            snapshot.Transitions.Select(transition => transition.Token).OrderBy(name => name, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Terminate_Preserves_Already_Terminal_Token_Outcomes() {
        // Terminate retires live work only: a Completed token keeps its recorded outcome and
        // contributes no cancellation transition of its own.
        var harness = CreateHarness(Token("t1", "Completed"), Token("t2", "Waiting", "await-approval"));

        var snapshot = await harness.Runner.TerminateAsync(harness.Process, null, CancellationToken.None);

        Assert.Equal("Terminated", snapshot.Process.State);
        Assert.Equal("Completed", snapshot.Tokens.Single(t => t.Name == "t1").State);
        Assert.Equal("Cancelled", snapshot.Tokens.Single(t => t.Name == "t2").State);
        Assert.Null(snapshot.Tokens.Single(t => t.Name == "t2").WaitingAtName);
        Assert.Single(snapshot.Transitions);
        Assert.Equal("processes/p1/tokens/t2", snapshot.Transitions[0].Token);
    }

    [Fact]
    public async Task CancelToken_CancelsOnlyTheTargetToken() {
        var harness = CreateHarness(Token("t1", "Waiting"), Token("t2", "Active"));

        var snapshot = await harness.Runner.CancelTokenAsync(harness.Tokens[0], null, CancellationToken.None);

        Assert.Equal("Cancelled", snapshot.Tokens.Single(t => t.Name == "t1").State);
        Assert.Equal("Active", snapshot.Tokens.Single(t => t.Name == "t2").State);
        Assert.Single(snapshot.Transitions);
    }

    [Fact]
    public async Task CancelToken_LeavesTheProcessRunning_WhileAnotherTokenIsLive() {
        var harness = CreateHarness(Token("t1", "Waiting"), Token("t2", "Active"));

        var snapshot = await harness.Runner.CancelTokenAsync(harness.Tokens[0], null, CancellationToken.None);

        Assert.Equal("Running", snapshot.Process.State);
        Assert.Equal("Active", snapshot.Tokens.Single(token => token.Name == "t2").State);
    }

    [Fact]
    public async Task CancelToken_MarksTheProcessCancelled_WhenItRetiresTheLastLiveToken() {
        var harness = CreateHarness(Token("t1", "Waiting"), Token("t2", "Completed"));

        var snapshot = await harness.Runner.CancelTokenAsync(harness.Tokens[0], null, CancellationToken.None);

        Assert.Equal("Cancelled", snapshot.Process.State);
    }

    [Fact]
    public async Task CancelToken_OnAnAlreadyTerminalToken_RejectsWithFailedPrecondition() {
        var harness = CreateHarness(Token("t1", "Completed"), Token("t2", "Active"));

        await Assert.ThrowsAsync<FailedPreconditionException>(
            async () => await harness.Runner.CancelTokenAsync(harness.Tokens[0], null, CancellationToken.None));
    }

    [Fact]
    public async Task CancelToken_WhenTheOwningProcessIsGone_RejectsWithNotFound() {
        var harness = CreateHarness(Token("t1", "Waiting"));

        var orphan = new SchemataProcessToken {
            Name          = "t9",
            CanonicalName = "processes/missing/tokens/t9",
            Process       = "processes/missing",
            State         = "Waiting",
        };

        await Assert.ThrowsAsync<NotFoundException>(
            async () => await harness.Runner.CancelTokenAsync(orphan, null, CancellationToken.None));
    }

    [Fact]
    public async Task CancelToken_ForATokenTheProcessDoesNotOwn_RejectsWithNotFound() {
        var harness = CreateHarness(Token("t1", "Waiting"));

        var stranger = new SchemataProcessToken {
            Name          = "t9",
            CanonicalName = "processes/p1/tokens/t9",
            Process       = "processes/p1",
            State         = "Waiting",
        };

        await Assert.ThrowsAsync<NotFoundException>(
            async () => await harness.Runner.CancelTokenAsync(stranger, null, CancellationToken.None));
    }

    private static SchemataProcessToken Token(string name, string state, string? waitingAt = null) {
        return new() {
            Name          = name,
            CanonicalName = $"processes/p1/tokens/{name}",
            Process       = "processes/p1",
            State         = state,
            WaitingAtName = waitingAt,
        };
    }

    private static Harness CreateHarness(params SchemataProcessToken[] tokens) {
        var registration = new ProcessRegistration {
            Name          = "termination-process",
            Engine        = FlowConstants.Engines.StateMachine,
            Definition    = new TerminationProcess(),
        };

        var harness = new Harness { Tokens = tokens };

        var registry = new Mock<IProcessRegistry>();
        registry.Setup(r => r.GetRegistration("termination-process", "1")).Returns(registration);

        var engine = new Mock<IFlowRuntime>();

        var process = new SchemataProcess {
            Name              = "p1",
            CanonicalName     = "processes/p1",
            DefinitionName    = "termination-process",
            DefinitionVersion = "1",
            State             = "Running",
        };
        harness.Process = process;

        var processes = Repository(process);
        var tokenRepo = Repository(tokens);
        processes.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(Mock.Of<IUnitOfWork>());

        var collection = new ServiceCollection()
                        .AddLogging()
                        .AddScoped(typeof(IResourceMutation<>), typeof(ResourceMutation<>))
                        .AddSingleton(registry.Object)
                        .AddSingleton<IOptions<SchemataFlowOptions>>(Options.Create(new SchemataFlowOptions()))
                        .AddSingleton(processes.Object)
                        .AddSingleton(tokenRepo.Object)
                        .AddSingleton(Repository<SchemataProcessTransition>().Object)
                        .AddSingleton(Repository<SchemataProcessSource>().Object)
                        .AddSingleton(Repository<SchemataProcessCompensation>().Object)
                        .AddKeyedSingleton<IFlowRuntime>(FlowConstants.Engines.StateMachine, engine.Object);
        collection.AddSchemataFlow();
        var services = collection.BuildServiceProvider();

        harness.Runner = services.GetRequiredService<FlowRunner>();

        return harness;
    }

    private static Mock<IRepository<T>> Repository<T>(params T[] items)
        where T : class {
        var data       = items.ToList();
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
                  .Returns((Func<IQueryable<T>, IQueryable<T>> predicate, CancellationToken _, QueryOptions _) =>
                               Async(predicate(data.AsQueryable()).ToList()));
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<T>, IQueryable<T>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<T>, IQueryable<T>> predicate, CancellationToken _, QueryOptions _) =>
                               new(predicate(data.AsQueryable()).SingleOrDefault()));
        repository.Setup(r => r.FirstOrDefaultAsync(It.IsAny<Func<IQueryable<T>, IQueryable<T>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<T>, IQueryable<T>> predicate, CancellationToken _, QueryOptions _) =>
                               new(predicate(data.AsQueryable()).FirstOrDefault()));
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
        public FlowRunner Runner { get; set; } = null!;

        public SchemataProcess Process { get; set; } = null!;

        public SchemataProcessToken[] Tokens { get; init; } = [];
    }

    private sealed class TerminationProcess : ProcessDefinition;
}
