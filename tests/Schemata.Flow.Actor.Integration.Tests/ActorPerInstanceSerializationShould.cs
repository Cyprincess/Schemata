using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Actor.Integration.Tests.Fixtures;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.StateMachine.Extensions;
using CompleteActivityRequest = Schemata.Flow.Foundation.Commands.CompleteActivityRequest;
using Schemata.Dispatch;
using Schemata.Actor.Skeleton;
using Schemata.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Schemata.Flow.Actor.Integration.Tests;

public sealed class ActorPerInstanceSerializationShould
{
    private const int ConcurrentTaskCount = 100;
    private static readonly TimeSpan CompletionDeadline = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task CompleteConcurrently_ThroughFacade_SerializesWithoutConflicts() {
        await RunConcurrentScenarioAsync(EntryPoint.Facade, withActor: true);
    }

    [Fact]
    public async Task CompleteConcurrently_ThroughRequestDispatcher_SerializesWithoutConflicts() {
        await RunConcurrentScenarioAsync(EntryPoint.RequestDispatcher, withActor: true);
    }

    [Fact]
    public async Task CompleteConcurrently_WithoutActorBridge_ProducesConcurrencyConflicts() {
        await RunConcurrentScenarioAsync(EntryPoint.Facade, withActor: false);
    }

    [Fact]
    public async Task CompleteThroughActor_RunsCommandAdvisorExactlyOncePerDispatch() {
        await using var harness = await ActorConcurrencyHarness.BuildAsync(withActor: true);
        var canonicalName = await StartProcessAsync(harness.Root);

        await using var scope      = harness.Root.CreateAsyncScope();
        var             dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var snapshot = await dispatcher.SendAsync<CompleteActivityRequest, ProcessSnapshot>(
            new(canonicalName, null, null), CancellationToken.None);

        Assert.Equal("Advance", Assert.Single(snapshot.Transitions).Event);
        Assert.Equal(1, harness.Advisor.InvocationCount);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Different_Process_Completes_While_The_First_Actor_Turn_Is_Held() {
        await using var harness = await ActorConcurrencyHarness.BuildAsync(withActor: true);
        var first = await StartProcessAsync(harness.Root);
        var second = await StartProcessAsync(harness.Root);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var scope = harness.Root.CreateAsyncScope();
        var parked = scope.ServiceProvider.GetRequiredService<IRequestExecutor>()
            .ExecuteAsync<CompleteActivityRequest, ProcessSnapshot>(new(first, null, null), new AdviceContext(scope.ServiceProvider), null,
                async (handler, request, context, ct) => {
                    Assert.NotSame(scope.ServiceProvider, context.ServiceProvider);
                    entered.SetResult();
                    await release.Task;
                    return await handler.HandleAsync(request, context, ct);
                }, default);
        try {
            await entered.Task.WaitAsync(CompletionDeadline);
            await using var other = harness.Root.CreateAsyncScope();
            var advanced = await CompleteOnceAsync(other.ServiceProvider, second, EntryPoint.RequestDispatcher).WaitAsync(CompletionDeadline);
            Assert.NotEmpty(advanced.Transitions);
            Assert.False(parked.IsCompleted);
        } finally {
            release.TrySetResult();
        }
        Assert.NotEmpty((await parked.WaitAsync(CompletionDeadline)).Transitions);
    }

    [Fact]
    public async Task Complete_WithAndWithoutActorBridge_ProducesEquivalentSnapshotShape() {
        await using var bare   = await ActorConcurrencyHarness.BuildAsync(withActor: false);
        await using var actor  = await ActorConcurrencyHarness.BuildAsync(withActor: true);
        var bareName  = await StartProcessAsync(bare.Root);
        var actorName = await StartProcessAsync(actor.Root);

        await using var bareScope  = bare.Root.CreateAsyncScope();
        await using var actorScope = actor.Root.CreateAsyncScope();

        var bareSnapshot = await bareScope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                                           .SendAsync<CompleteActivityRequest, ProcessSnapshot>(
                                               new(bareName, null, null), CancellationToken.None);
        var actorSnapshot = await actorScope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                                             .SendAsync<CompleteActivityRequest, ProcessSnapshot>(
                                                 new(actorName, null, null), CancellationToken.None);

        Assert.Equal(bareSnapshot.Process.DefinitionName, actorSnapshot.Process.DefinitionName);
        Assert.Equal(bareSnapshot.Process.State, actorSnapshot.Process.State);
        Assert.Equal(bareSnapshot.Tokens.Count, actorSnapshot.Tokens.Count);
        Assert.Equal(bareSnapshot.Tokens[0].StateName, actorSnapshot.Tokens[0].StateName);
        Assert.Equal(bareSnapshot.Transitions.Count, actorSnapshot.Transitions.Count);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Matched_Catch_Serializes_With_Writes_For_Same_Process_While_Other_Process_Overlaps() {
        var events            = new ConcurrentQueue<string>();
        var writeEnteredA     = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriteA     = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var matchCallsA       = 0;
        var matchCallsB       = 0;
        IServiceProvider? seenScopeA = null;
        IServiceProvider? seenScopeB = null;

        var services = new ServiceCollection();
        services.AddLogging();
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseFlow().UseStateMachine().UseActor();
        builder.UseActor();
        builder.Invoke(services);

        // Install gated keyed handler terminals at FlowConstants.Handlers.Default (the real actor execution boundary).
        services.AddKeyedScoped<IRequestHandler<CompleteActivityRequest, ProcessSnapshot>>(
            FlowConstants.Handlers.Default,
            (_, _) => new GatedCompleteHandler(writeEnteredA, releaseWriteA, events));
        services.AddKeyedScoped<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>>(
            FlowConstants.Handlers.Default,
            (_, _) => new RecordingMatchedCatchHandler((request, advice) => {
                if (request.ProcessCanonicalName == "processes/a") {
                    Interlocked.Increment(ref matchCallsA);
                    seenScopeA = advice.ServiceProvider;
                    events.Enqueue("match-a-enter");
                    events.Enqueue("match-a-exit");
                } else {
                    Interlocked.Increment(ref matchCallsB);
                    seenScopeB = advice.ServiceProvider;
                    events.Enqueue("match-b-enter");
                    events.Enqueue("match-b-exit");
                }

                return new SignalDeliveryResult(request.ProcessCanonicalName, SignalDeliveryStatus.Delivered);
            }));

        await using var root = services.BuildServiceProvider();
        try {
            await using var scopeWriteA = root.CreateAsyncScope();
            await using var scopeMatchA = root.CreateAsyncScope();
            await using var scopeMatchB = root.CreateAsyncScope();

            var writeATask = scopeWriteA.ServiceProvider.GetRequiredService<IRequestExecutor>()
                .StartAsync<CompleteActivityRequest, ProcessSnapshot>(
                    new("processes/a", null, null), scopeWriteA.ServiceProvider, CancellationToken.None);

            await writeEnteredA.Task.WaitAsync(CompletionDeadline);

            var matchATask = scopeMatchA.ServiceProvider.GetRequiredService<IRequestExecutor>()
                .StartAsync<DeliverMatchedCatchRequest, SignalDeliveryResult>(
                    new("processes/a", "orders/approved", new object(), "processes/a/tokens/t1", new HashSet<string> { "approval" }),
                    scopeMatchA.ServiceProvider,
                    CancellationToken.None);

            var matchBResult = await scopeMatchB.ServiceProvider.GetRequiredService<IRequestExecutor>()
                .StartAsync<DeliverMatchedCatchRequest, SignalDeliveryResult>(
                    new("processes/b", "orders/approved", new object(), "processes/b/tokens/t1", new HashSet<string> { "approval" }),
                    scopeMatchB.ServiceProvider,
                    CancellationToken.None)
                .WaitAsync(CompletionDeadline);

            // Process B entered and finished while process A's write turn was still held;
            // process A's matched catch has NOT entered yet.
            Assert.Equal(SignalDeliveryStatus.Delivered, matchBResult.Status);
            Assert.Equal(1, Volatile.Read(ref matchCallsB));
            Assert.Equal(0, Volatile.Read(ref matchCallsA));
            Assert.False(matchATask.IsCompleted);
            Assert.NotNull(seenScopeB);
            Assert.NotSame(scopeMatchB.ServiceProvider, seenScopeB);

            releaseWriteA.SetResult();

            await writeATask.WaitAsync(CompletionDeadline);
            var matchAResult = await matchATask.WaitAsync(CompletionDeadline);

            Assert.Equal(SignalDeliveryStatus.Delivered, matchAResult.Status);
            Assert.Equal(1, Volatile.Read(ref matchCallsA));
            Assert.NotNull(seenScopeA);
            Assert.NotSame(scopeMatchA.ServiceProvider, seenScopeA);

            var log            = events.ToArray();
            var idxWriteAEnter = Array.IndexOf(log, "write-a-enter");
            var idxMatchBExit  = Array.IndexOf(log, "match-b-exit");
            var idxWriteAExit  = Array.IndexOf(log, "write-a-exit");
            var idxMatchAEnter = Array.IndexOf(log, "match-a-enter");
            Assert.True(idxWriteAEnter >= 0 && idxMatchBExit > idxWriteAEnter && idxWriteAExit > idxMatchBExit && idxMatchAEnter > idxWriteAExit,
                $"Unexpected turn order: {string.Join(" -> ", log)}");
        } finally {
            releaseWriteA.TrySetResult();
            await using var cleanup = root.CreateAsyncScope();
            var actors = cleanup.ServiceProvider.GetRequiredService<IActorSystem>();
            await Task.WhenAll(actors.StopAsync(new("flow", "processes/a")), actors.StopAsync(new("flow", "processes/b")));
        }
    }

    private sealed class GatedCompleteHandler(
        TaskCompletionSource    entered,
        TaskCompletionSource    release,
        ConcurrentQueue<string> events
    ) : IRequestHandler<CompleteActivityRequest, ProcessSnapshot>
    {
        public async Task<ProcessSnapshot> HandleAsync(CompleteActivityRequest request, AdviceContext context, CancellationToken ct = default) {
            events.Enqueue("write-a-enter");
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            events.Enqueue("write-a-exit");
            return new ProcessSnapshot {
                Process     = new SchemataProcess { CanonicalName = request.ProcessCanonicalName },
                Tokens      = [],
                Transitions = [],
            };
        }
    }

    private sealed class RecordingMatchedCatchHandler(
        Func<DeliverMatchedCatchRequest, AdviceContext, SignalDeliveryResult> handle
    ) : IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>
    {
        public Task<SignalDeliveryResult> HandleAsync(DeliverMatchedCatchRequest request, AdviceContext context, CancellationToken ct = default) {
            return Task.FromResult(handle(request, context));
        }
    }

    private static async Task RunConcurrentScenarioAsync(EntryPoint entry, bool withActor) {
        var firstTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contender = new TaskCompletionSource<Task<ProcessSnapshot>>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await ActorConcurrencyHarness.BuildAsync(withActor, armCatch: async (context, ct) => {
            if (context.Token.WaitingAtName is not null && firstTurn.TrySetResult()) {
                await release.Task.WaitAsync(CompletionDeadline, ct);
            }
        });
        var canonicalName = await StartProcessAsync(harness.Root);
        var started = Assert.Single(await ReadTransitionsAsync(harness.Root, canonicalName));
        Assert.Equal("Start", started.Event);

        harness.Advisor.OnContenderDispatch = task => contender.SetResult(task);
        using var deadline = new CancellationTokenSource(CompletionDeadline);
        var admit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<Task<ProcessSnapshot?>>(ConcurrentTaskCount) { CompleteAsync(Task.CompletedTask) };
        ProcessSnapshot?[] results;
        try {
            await firstTurn.Task.WaitAsync(deadline.Token);
            for (var i = 1; i < ConcurrentTaskCount; i++) {
                calls.Add(CompleteAsync(admit.Task));
            }
            admit.SetResult();

            var dispatched = await contender.Task.WaitAsync(deadline.Token);
            Assert.False(calls[0].IsCompleted);
            if (withActor) {
                Assert.False(dispatched.IsCompleted);
            } else {
                await Assert.ThrowsAsync<AbortedException>(() => dispatched.WaitAsync(deadline.Token));
            }
        } finally {
            release.TrySetResult();
            admit.TrySetResult();
            results = await Task.WhenAll(calls).WaitAsync(CleanupTimeout);
        }

        var winner = Assert.IsType<ProcessSnapshot>(results[0]);
        var advance = Assert.Single(winner.Transitions);
        Assert.Equal((TransitionKind.Move, "Advance", "Doing"), (advance.Kind, advance.Event, advance.Previous));
        var waiting = Assert.Single(winner.Tokens);
        Assert.False(string.IsNullOrEmpty(waiting.WaitingAtName));
        if (withActor) {
            Assert.All(results, Assert.NotNull);
        }
        Assert.All(results.Skip(1).OfType<ProcessSnapshot>(), snapshot => {
            Assert.Empty(snapshot.Transitions);
            var token = Assert.Single(snapshot.Tokens);
            Assert.Equal((canonicalName, "Waiting"), (snapshot.Process.CanonicalName, snapshot.Process.State));
            Assert.Equal((waiting.CanonicalName, "Doing", waiting.WaitingAtName, "Waiting"),
                (token.CanonicalName, token.StateName, token.WaitingAtName, token.State));
        });
        Assert.Equal((canonicalName, "Waiting", "Doing", "Waiting"),
            (winner.Process.CanonicalName, winner.Process.State, waiting.StateName, waiting.State));

        var rows = await ReadTransitionsAsync(harness.Root, canonicalName);
        Assert.Collection(rows.OrderBy(row => row.Event, StringComparer.Ordinal),
            row => Assert.Equal(("Advance", TransitionKind.Move, waiting.CanonicalName), (row.Event, row.Kind, row.Token)),
            row => Assert.Equal((started.Uid, started.CanonicalName, "Start", waiting.CanonicalName),
                (row.Uid, row.CanonicalName, row.Event, row.Token)));

        async Task<ProcessSnapshot?> CompleteAsync(Task admission) {
            await admission;
            await using var scope = harness.Root.CreateAsyncScope();
            try {
                return await CompleteOnceAsync(scope.ServiceProvider, canonicalName, entry, deadline.Token);
            } catch (AbortedException) when (!withActor) {
                return null;
            }
        }
    }

    private static async Task<List<SchemataProcessTransition>> ReadTransitionsAsync(IServiceProvider root, string canonicalName) {
        await using var scope = root.CreateAsyncScope();
        var transitions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>();
        var rows = new List<SchemataProcessTransition>();
        await foreach (var row in transitions.ListAsync<SchemataProcessTransition>(q => q.Where(t => t.Process == canonicalName))) {
            rows.Add(row);
        }
        return rows;
    }

    private static Task<ProcessSnapshot> CompleteOnceAsync(
        IServiceProvider services, string canonicalName, EntryPoint entry, CancellationToken ct = default
    ) {
        return entry switch {
            EntryPoint.Facade => CompleteThroughFacadeAsync(services, canonicalName, ct),
            EntryPoint.RequestDispatcher => services.GetRequiredService<IRequestDispatcher>()
                                                     .SendAsync<CompleteActivityRequest, ProcessSnapshot>(new(canonicalName, null, null), ct),
            _ => throw new ArgumentOutOfRangeException(nameof(entry)),
        };
    }

    private static async Task<ProcessSnapshot> CompleteThroughFacadeAsync(IServiceProvider services, string canonicalName, CancellationToken ct) {
        var runner  = services.GetRequiredService<IFlowRunner>();
        var process = new SchemataProcess { CanonicalName = canonicalName };
        return await runner.CompleteAsync(process, null, (ClaimsPrincipal?)null, ct);
    }

    private static async Task<string> StartProcessAsync(IServiceProvider root) {
        await using var scope   = root.CreateAsyncScope();
        var             runner  = scope.ServiceProvider.GetRequiredService<IFlowRunner>();
        var             process = await runner.StartAsync("ConcurrentActivityProcess");
        return Assert.IsType<string>(process.CanonicalName);
    }

    private enum EntryPoint
    {
        Facade,
        RequestDispatcher,
    }
}
