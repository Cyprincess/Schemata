﻿using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Actor.Event;
using Schemata.Actor.Skeleton;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Event.Foundation.Entities;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;
using Schemata.Flow.Event.Events;
using Schemata.Flow.Event.Handlers;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Scheduling.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Tests.Shared;
using Xunit;
using FlowRunner = Schemata.Flow.Foundation.FlowRunner<
    Schemata.Flow.Skeleton.Entities.SchemataProcess, Schemata.Flow.Skeleton.Entities.SchemataProcessToken>;
using IFlowRunner = Schemata.Flow.Foundation.IFlowRunner<
    Schemata.Flow.Skeleton.Entities.SchemataProcess, Schemata.Flow.Skeleton.Entities.SchemataProcessToken>;

namespace Schemata.Flow.Event.Integration.Tests;

/// <summary>
///     Integration acceptance for Flow event composition, correlated message waits, stale-projection
///     racing, and non-fallback boundaries over real SQLite persistence.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EventCompositionShould : IAsyncLifetime
{
    private const string SignalName   = "broadcast-signal";
    private const string ApprovalName = "orders/approved";
    private const string RepeatName   = "repeat";
    private const string RerouteName  = "reroute/notice";
    private const string BoundaryName = "boundary/notice";
    private const string GuardedName = "guarded/ready";

    private readonly string _dbPath = $"{Guid.NewGuid():n}.db";
    private readonly string _effectsDbPath = $"{Guid.NewGuid():n}.db";

    private IHost _host = null!;

    private IServiceProvider Root => _host.Services;

    private CountingMatchAdvisor MatchedCatches { get; } = new();

    private RecordingSignalHandler TypedHandler { get; } = new();

    private SuspendingConsumeAdvisor ConsumeGate { get; } = new();

    private Operations? _vetoedOperation;
    private readonly GuardProbe _guard = new();
    private readonly ProcessFailureRecorder _failures = new();

    public async Task InitializeAsync() {
        var hostBuilder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var services = hostBuilder.Services;
        services.AddDbContextFactory<EventCompositionDbContext>(options => options.UseSqlite($"Data Source={_dbPath}")
                                                                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataProcess, EfCoreRepository<EventCompositionDbContext, SchemataProcess>>();
        services.AddRepository<SchemataProcessToken, EfCoreRepository<EventCompositionDbContext, SchemataProcessToken>>();
        services.AddRepository<SchemataProcessTransition, EfCoreRepository<EventCompositionDbContext, SchemataProcessTransition>>();
        services.AddRepository<SchemataProcessSource, EfCoreRepository<EventCompositionDbContext, SchemataProcessSource>>();
        services.AddRepository<SchemataProcessCompensation, EfCoreRepository<EventCompositionDbContext, SchemataProcessCompensation>>();
        services.AddRepository<SchemataProcessParticipant, EfCoreRepository<EventCompositionDbContext, SchemataProcessParticipant>>();
        services.AddDbContextFactory<EffectDbContext>(options => options.UseSqlite($"Data Source={_effectsDbPath}")
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataFlowEffectIntent, EfCoreRepository<EffectDbContext, SchemataFlowEffectIntent>>();
        services.AddRepository<SchemataEventSubscription, EfCoreRepository<EventCompositionDbContext, SchemataEventSubscription>>();
        services.AddScoped<IUnitOfWork<EventCompositionDbContext>, EfCoreUnitOfWork<EventCompositionDbContext>>();
        services.AddOptions<SchemataFlowOptions>();
        FlowFixtureServices.AddResourceTypeResolver(services, typeof(SchemataProcess), typeof(SchemataProcessToken), typeof(SchemataEventSubscription));
        FlowFixtureServices.AddFlowServices(services);

        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .RegisterEvent<ReviewSignal>(SignalName)
               .RegisterEvent<Notice>(ApprovalName)
               .RegisterEvent<RepeatSignal>(RepeatName)
               .RegisterEvent<RerouteNotice>(RerouteName)
               .RegisterEvent<BoundaryNotice>(BoundaryName)
               .RegisterEvent<GuardedSignal>(GuardedName)
               .UseProducer(producer => producer.UseInProcess())
               .UseConsumer(consumer => consumer.UseInProcess().MatchDynamic(FlowConstants.EventSubscriptions.Kind));
        builder.UseActor(actor => {
            actor.Register<CompositionRecorderActor>("recorder");
            actor.UseEvent().RouteEvent<ReviewSignal, ReviewSignalRoute>();
        });
        builder.UseFlow().UseEvent();
        builder.Invoke(services);

        services.AddSingleton<IEventHandler<ReviewSignal>>(TypedHandler);
        services.AddSingleton<IRequestPipelineAdvisor<DeliverMatchedCatchRequest, SignalDeliveryResult>>(MatchedCatches);
        services.AddSingleton<IEventConsumeAdvisor>(ConsumeGate);
        services.AddSingleton(_guard);
        services.AddSingleton<IEventHandler<ProcessFailedEvent>>(_failures);
        services.AddSingleton<IRepositoryAddAdvisor<SchemataEventSubscription>>(new SubscriptionWriteVeto(this, Operations.Create));
        services.AddSingleton<IRepositoryUpdateAdvisor<SchemataEventSubscription>>(new SubscriptionWriteVeto(this, Operations.Update));
        services.AddSingleton<IRepositoryRemoveAdvisor<SchemataEventSubscription>>(new SubscriptionWriteVeto(this, Operations.Delete));

        _host = hostBuilder.Build();

        await using var scope = Root.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<EventCompositionDbContext>().Database.EnsureCreatedAsync();
        await scope.ServiceProvider.GetRequiredService<EffectDbContext>().Database.EnsureCreatedAsync();
        await _host.StartAsync();
    }

    public async Task DisposeAsync() {
        await _host.StopAsync();
        await using (var scope = Root.CreateAsyncScope()) {
            var db = scope.ServiceProvider.GetRequiredService<EventCompositionDbContext>();
            await db.Database.EnsureDeletedAsync();
            await scope.ServiceProvider.GetRequiredService<EffectDbContext>().Database.EnsureDeletedAsync();
        }

        _host.Dispose();

        if (System.IO.File.Exists(_dbPath)) {
            System.IO.File.Delete(_dbPath);
        }
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Publish_Message_Only_To_The_Correlated_Live_Token() {
        await using (var scope = Root.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<IProcessRegistry>()
                       .RegisterAsync<CorrelatedMessageProcess>(FlowConstants.Engines.Bpmn);
        }

        string firstProcess;
        string secondProcess;
        await using (var scope = Root.CreateAsyncScope()) {
            var runner = scope.ServiceProvider.GetRequiredService<IFlowRunner>();
            firstProcess  = (await runner.StartAsync(nameof(CorrelatedMessageProcess))).CanonicalName!;
            secondProcess = (await runner.StartAsync(nameof(CorrelatedMessageProcess))).CanonicalName!;
        }

        var firstToken  = await ReadSingleTokenAsync(firstProcess);
        var secondToken = await ReadSingleTokenAsync(secondProcess);
        Assert.Equal("approval", firstToken.WaitingAtName);
        Assert.Equal("approval", secondToken.WaitingAtName);

        var firstInitialTransitions  = await ReadTransitionUidsAsync(firstProcess);
        var secondInitialTransitions = await ReadTransitionUidsAsync(secondProcess);

        // 1. Missing token key -> neither advances.
        await PublishAsync(new Notice("m1"), new Dictionary<string, string> {
            [FlowConstants.EventSubscriptions.ProcessKey] = firstProcess,
        });
        // 2. First process paired with second token -> neither advances.
        await PublishAsync(new Notice("m2"), new Dictionary<string, string> {
            [FlowConstants.EventSubscriptions.ProcessKey] = firstProcess,
            [FlowConstants.EventSubscriptions.TokenKey]   = secondToken.CanonicalName!,
        });
        // 3. Wrong token value -> neither advances.
        await PublishAsync(new Notice("m3"), new Dictionary<string, string> {
            [FlowConstants.EventSubscriptions.ProcessKey] = firstProcess,
            [FlowConstants.EventSubscriptions.TokenKey]   = "processes/wrong/tokens/nope",
        });
        // 4. Wrong key casing -> neither advances (ordinal correlation keys).
        await PublishAsync(new Notice("m4"), new Dictionary<string, string> {
            ["FLOW-PROCESS"] = firstProcess,
            ["FLOW-TOKEN"]   = firstToken.CanonicalName!,
        });

        Assert.Equal("approval", (await ReadSingleTokenAsync(firstProcess)).WaitingAtName);
        Assert.Equal("approval", (await ReadSingleTokenAsync(secondProcess)).WaitingAtName);
        Assert.Equal(firstInitialTransitions, await ReadTransitionUidsAsync(firstProcess));
        Assert.Equal(secondInitialTransitions, await ReadTransitionUidsAsync(secondProcess));

        // 5. Exact correlation for the first token advances ONLY the first token.
        var matching = new Dictionary<string, string> {
            [FlowConstants.EventSubscriptions.ProcessKey] = firstProcess,
            [FlowConstants.EventSubscriptions.TokenKey]   = firstToken.CanonicalName!,
        };
        await PublishAsync(new Notice("hit"), matching);

        var firstAfter  = await ReadSingleTokenAsync(firstProcess);
        var secondAfter = await ReadSingleTokenAsync(secondProcess);
        Assert.Null(firstAfter.WaitingAtName);
        Assert.Equal("end", firstAfter.StateName);
        Assert.Equal("Completed", firstAfter.State);
        Assert.Equal("approval", secondAfter.WaitingAtName);
        var firstAdvancedTransitions = await ReadTransitionUidsAsync(firstProcess);
        Assert.True(firstAdvancedTransitions.Count > firstInitialTransitions.Count);
        Assert.Equal(secondInitialTransitions, await ReadTransitionUidsAsync(secondProcess));

        // 6. Duplicate delivery after leaving the wait writes no additional transitions.
        await PublishAsync(new Notice("dup"), matching);
        Assert.Equal(firstAdvancedTransitions, await ReadTransitionUidsAsync(firstProcess));
        Assert.Equal(secondInitialTransitions, await ReadTransitionUidsAsync(secondProcess));

        await PublishAsync(new Notice("other"), new Dictionary<string, string> {
            [FlowConstants.EventSubscriptions.ProcessKey] = secondProcess,
            [FlowConstants.EventSubscriptions.TokenKey] = secondToken.CanonicalName!,
        });
        Assert.Equal("Completed", (await ReadSingleTokenAsync(secondProcess)).State);
        Assert.Equal(firstAdvancedTransitions, await ReadTransitionUidsAsync(firstProcess));
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Stale_Projection_Suspended_In_Advisor_Does_Not_Advance_Same_Name_Next_Catch_Or_Terminal_Token() {
        await using (var scope = Root.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<IProcessRegistry>()
                       .RegisterAsync<RepeatedSignalProcess>(FlowConstants.Engines.Bpmn);
        }

        // Case A: token leaves "first" and parks on "second" (which catches the SAME signal name "repeat")
        // while the first publish is suspended in the consume advisor with projection Elements = { "first" }.
        string processName;
        await using (var scope = Root.CreateAsyncScope()) {
            var runner = scope.ServiceProvider.GetRequiredService<IFlowRunner>();
            processName = (await runner.StartAsync(nameof(RepeatedSignalProcess))).CanonicalName!;
        }

        Assert.Equal("first", (await ReadSingleTokenAsync(processName)).WaitingAtName);

        var entered = new TaskCompletionSource<IReadOnlyList<EventSubscriptionMatch>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsumeGate.Arm(RepeatName, matches => {
            entered.TrySetResult(matches);
            return release.Task;
        });

        var suspendedPublish = Task.Run(() => PublishAsync(new RepeatSignal()));
        IReadOnlyList<EventSubscriptionMatch> capturedMatches;
        try {
            capturedMatches = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(capturedMatches, m => m.Target == processName && m.Element == "first");

            // While suspended, move the token from "first" to "second" in another real scope.
            await using (var moveScope = Root.CreateAsyncScope()) {
                var delivery = moveScope.ServiceProvider.GetRequiredService<IRequestHandler<DeliverSignalRequest, SignalDeliveryResult>>();
                var moved = await delivery.HandleAsync(new(processName, RepeatName, null, null, null),
                    new AdviceContext(moveScope.ServiceProvider), CancellationToken.None);
                Assert.Equal(SignalDeliveryStatus.Delivered, moved.Status);
            }

            Assert.Equal("second", (await ReadSingleTokenAsync(processName)).WaitingAtName);
        } finally {
            ConsumeGate.Clear();
            release.TrySetResult();
        }

        await suspendedPublish.WaitAsync(TimeSpan.FromSeconds(5));

        // Releasing the stale projection MUST NOT advance "second"!
        var afterStale = await ReadSingleTokenAsync(processName);
        Assert.Equal("second", afterStale.WaitingAtName);
        var transitionsAtSecond = await ReadTransitionUidsAsync(processName);

        // Case B: suspend again while at "second", terminate the process in another scope, then release.
        entered = new TaskCompletionSource<IReadOnlyList<EventSubscriptionMatch>>(TaskCreationOptions.RunContinuationsAsynchronously);
        release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsumeGate.Arm(RepeatName, matches => {
            entered.TrySetResult(matches);
            return release.Task;
        });

        var suspendedTerminal = Task.Run(() => PublishAsync(new RepeatSignal()));
        try {
            var terminalMatches = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(terminalMatches, m => m.Target == processName && m.Element == "second");

            await using (var termScope = Root.CreateAsyncScope()) {
                var runner = termScope.ServiceProvider.GetRequiredService<IFlowRunner>();
                var proc   = await termScope.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>()
                    .FirstOrDefaultAsync(q => q.Where(p => p.CanonicalName == processName));
                await runner.TerminateAsync(proc!, null, CancellationToken.None);
            }
        } finally {
            ConsumeGate.Clear();
            release.TrySetResult();
        }

        var transitionsAfterTerminate = await ReadTransitionUidsAsync(processName);
        await suspendedTerminal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(transitionsAfterTerminate, await ReadTransitionUidsAsync(processName));
        Assert.True(transitionsAfterTerminate.Count >= transitionsAtSecond.Count);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Stale_Projection_Does_Not_Fire_Rerouted_Gateway_EventSubProcess_Or_Detached_Boundary() {
        await using (var scope = Root.CreateAsyncScope()) {
            var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
            await registry.RegisterAsync<ReroutedGatewayWithEventSubProcess>(FlowConstants.Engines.Bpmn);
            await registry.RegisterAsync<DetachedBoundaryProcess>(FlowConstants.Engines.Bpmn);
        }

        // Case 1: Rerouted gateway + event subprocess sharing the same signal name.
        // Token moves from gateway branch "catch-reroute" to user task "after-escape"; an event subprocess
        // also listens for "reroute/notice", so a stale projection for "catch-reroute" must NOT fall back
        // into the event subprocess!
        string gatewayProcess;
        await using (var scope = Root.CreateAsyncScope()) {
            gatewayProcess = (await scope.ServiceProvider.GetRequiredService<IFlowRunner>()
                .StartAsync(nameof(ReroutedGatewayWithEventSubProcess))).CanonicalName!;
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsumeGate.Arm(RerouteName, _ => {
            entered.TrySetResult();
            return release.Task;
        });

        var staleGatewayPublish = Task.Run(() => PublishAsync(new RerouteNotice()));
        HashSet<Guid> transitionsAfterReroute;
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using (var escapeScope = Root.CreateAsyncScope()) {
                var delivery = escapeScope.ServiceProvider.GetRequiredService<IRequestHandler<DeliverSignalRequest, SignalDeliveryResult>>();
                var escaped = await delivery.HandleAsync(new(gatewayProcess, "escape", null, null, null),
                    new AdviceContext(escapeScope.ServiceProvider), CancellationToken.None);
                Assert.Equal(SignalDeliveryStatus.Delivered, escaped.Status);
            }

            Assert.Contains(await ReadTokensAsync(gatewayProcess), t => t.StateName == "after-escape" && t.State == "Active");
            transitionsAfterReroute = await ReadTransitionUidsAsync(gatewayProcess);
        } finally {
            ConsumeGate.Clear();
            release.TrySetResult();
        }

        await staleGatewayPublish.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(transitionsAfterReroute, await ReadTransitionUidsAsync(gatewayProcess));
        Assert.Contains(await ReadTokensAsync(gatewayProcess), t => t.StateName == "after-escape" && t.State == "Active");

        // Case 2: Boundary detached from its host (host completed onto next activity with another boundary
        // catching the same signal name): stale projection for "boundary-first" must NOT fire "boundary-second"!
        string boundaryProcess;
        await using (var scope = Root.CreateAsyncScope()) {
            boundaryProcess = (await scope.ServiceProvider.GetRequiredService<IFlowRunner>()
                .StartAsync(nameof(DetachedBoundaryProcess))).CanonicalName!;
        }

        entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsumeGate.Arm(BoundaryName, _ => {
            entered.TrySetResult();
            return release.Task;
        });

        var staleBoundaryPublish = Task.Run(() => PublishAsync(new BoundaryNotice()));
        HashSet<Guid> transitionsAfterHostMove;
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using (var moveScope = Root.CreateAsyncScope()) {
                var runner = moveScope.ServiceProvider.GetRequiredService<IFlowRunner>();
                var proc   = await moveScope.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>()
                    .FirstOrDefaultAsync(q => q.Where(p => p.CanonicalName == boundaryProcess));
                await runner.CompleteAsync(proc!, null, null, CancellationToken.None);
            }

            Assert.Equal("host-second", (await ReadSingleTokenAsync(boundaryProcess)).StateName);
            transitionsAfterHostMove = await ReadTransitionUidsAsync(boundaryProcess);
        } finally {
            ConsumeGate.Clear();
            release.TrySetResult();
        }

        await staleBoundaryPublish.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(transitionsAfterHostMove, await ReadTransitionUidsAsync(boundaryProcess));
        Assert.Equal("host-second", (await ReadSingleTokenAsync(boundaryProcess)).StateName);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Same_Scoped_Runner_Rearms_Real_Catch_Subscriptions_Through_Completed_Units() {
        await using var scope = Root.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var registry = services.GetRequiredService<IProcessRegistry>();
        await registry.RegisterAsync<RepeatedSignalProcess>(FlowConstants.Engines.Bpmn);
        var runner = services.GetRequiredService<IFlowRunner>();
        var process = await runner.StartAsync(nameof(RepeatedSignalProcess));
        var processName = Assert.IsType<string>(process.CanonicalName);
        var before = await ReadStateAsync(processName);
        var original = AssertWaiting(before, "first");
        var token = Assert.Single(before.Tokens);

        var persistence = services.GetRequiredService<ProcessPersistence<SchemataProcess, SchemataProcessToken,
            SchemataProcessTransition, SchemataProcessCompensation, SchemataProcessSource>>();
        await persistence.ExecuteAsync(services, async (unit, ct) => {
            var execution = FlowTestCreation.Context(unit.UnitOfWork, services);
            var definition = new RepeatedSignalProcess();
            var drop = new FlowTransitionContext {
                Execution = execution,
                Definition = definition,
                Snapshot = new() { Process = process, Tokens = [], Transitions = [] },
                Token = new() {
                    CanonicalName = Assert.IsType<string>(token.CanonicalName),
                    ScopeName = token.ScopeName,
                    StateName = "end",
                    Status = "Completed",
                },
                PreviousWaitingAtName = "first",
                UnitOfWork = unit.UnitOfWork,
            };
            var arm = new FlowTransitionContext {
                Execution = execution,
                Definition = definition,
                Snapshot = new() { Process = process, Tokens = [token], Transitions = [] },
                Token = TokenSnapshotFactory.From(token),
                UnitOfWork = unit.UnitOfWork,
            };

            var dropping = services.GetServices<IFlowCatchHandler>().OfType<FlowEventCatchHandler>().Single();
            await dropping.ArmAsync(drop, ct);
            var arming = services.GetServices<IFlowCatchHandler>().OfType<FlowEventCatchHandler>().Single();
            await arming.ArmAsync(arm, ct);
            await dropping.ArmAsync(drop, ct);
            await arming.ArmAsync(arm, ct);
        }, CancellationToken.None);

        Assert.NotEqual(original.Uid, AssertWaiting(await ReadStateAsync(processName), "first").Uid);
        var delivery = services.GetRequiredService<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>>();
        var advice = new AdviceContext(services);
        var first = await delivery.HandleAsync(new(processName, RepeatName, new RepeatSignal(), null, Catch("first")), advice, default);
        Assert.Equal(SignalDeliveryStatus.Delivered, first.Status);
        AssertWaiting(await ReadStateAsync(processName), "second");
        var second = await delivery.HandleAsync(new(processName, RepeatName, new RepeatSignal(), null, Catch("second")), advice, default);
        Assert.Equal(SignalDeliveryStatus.Delivered, second.Status);
        var completed = await ReadStateAsync(processName);
        Assert.Equal("Completed", completed.Process.State);
        var completedToken = Assert.Single(completed.Tokens);
        Assert.Equal("Completed", completedToken.State);
        Assert.Equal("end", completedToken.StateName);
        Assert.Null(completedToken.WaitingAtName);
        Assert.Empty(completed.Subscriptions);
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(Operations.Create)]
    [InlineData(Operations.Update)]
    [InlineData(Operations.Delete)]
    public async Task Roll_Back_The_Entire_Transition_When_A_Wait_Subscription_Write_Is_Vetoed(Operations operation) {
        await using var scope = Root.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var registry = services.GetRequiredService<IProcessRegistry>();
        await registry.RegisterAsync<RepeatedSignalProcess>(FlowConstants.Engines.Bpmn);
        var runner = services.GetRequiredService<IFlowRunner>();
        var process = await runner.StartAsync(nameof(RepeatedSignalProcess));
        var processName = Assert.IsType<string>(process.CanonicalName);
        var firstWait = AssertWaiting(await ReadStateAsync(processName), "first");

        SchemataEventSubscription? stale = null;
        if (operation == Operations.Update) {
            var mutation = services.GetRequiredService<IResourceMutation<SchemataEventSubscription>>();
            stale = new() {
                SubscriptionId = $"{FlowConstants.EventSubscriptions.Kind}:{processName}:second:broadcast",
                Kind           = FlowConstants.EventSubscriptions.Kind,
                Element        = "second",
                EventType      = "stale-repeat",
                Target         = processName,
            };
            Assert.Equal(MutationResult.Applied, await mutation.CreateAsync(stale));
        }

        var before = await ReadStateAsync(processName);
        var transitionsBefore = await ReadTransitionUidsAsync(processName);
        var delivery = services.GetRequiredService<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>>();
        var request = new DeliverMatchedCatchRequest(processName, RepeatName, new RepeatSignal(), null, Catch("first"));
        _vetoedOperation = operation;
        var vetoed = await delivery.HandleAsync(request, new AdviceContext(services), CancellationToken.None);

        Assert.Equal(SignalDeliveryStatus.Failed, vetoed.Status);
        Assert.IsType<FailedPreconditionException>(vetoed.Error);
        Assert.Equal(processName, Assert.Single(_failures.Events).ProcessCanonicalName);
        var rolledBack = await ReadStateAsync(processName);
        Assert.Equal("Waiting", rolledBack.Process.State);
        Assert.Equal(before.Process.Timestamp, rolledBack.Process.Timestamp);
        var waiting = Assert.Single(rolledBack.Tokens);
        Assert.Equal("Waiting", waiting.State);
        Assert.Equal("first", waiting.WaitingAtName);
        Assert.Equal(Assert.Single(before.Tokens).Timestamp, waiting.Timestamp);
        Assert.Equal(transitionsBefore, await ReadTransitionUidsAsync(processName));
        var retained = Assert.Single(rolledBack.Subscriptions, row => row.Uid == firstWait.Uid);
        Assert.Equal("repeat", retained.EventType);
        if (stale is null) {
            Assert.Single(rolledBack.Subscriptions);
        } else {
            var retainedStale = Assert.Single(rolledBack.Subscriptions, row => row.Uid != firstWait.Uid);
            Assert.Equal(stale.Uid, retainedStale.Uid);
            Assert.Equal("stale-repeat", retainedStale.EventType);
        }

        _vetoedOperation = null;
        var retried = await delivery.HandleAsync(request, new AdviceContext(services), CancellationToken.None);
        Assert.Equal(SignalDeliveryStatus.Delivered, retried.Status);
        var nextWait = AssertWaiting(await ReadStateAsync(processName), "second");
        Assert.NotEmpty((await ReadTransitionUidsAsync(processName)).Except(transitionsBefore));
        if (stale is not null) {
            Assert.Equal(stale.Uid, nextWait.Uid);
        }
    }

    [Theory]
    [InlineData(FlowConstants.Engines.StateMachine)]
    [InlineData(FlowConstants.Engines.Bpmn)]
    [Trait("Layer", "Integration")]
    public async Task Keep_The_Active_Wait_When_The_Guard_Rejects_And_Advance_Only_On_Accepted_Payload(string engine) {
        string processName;
        await using (var scope = Root.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<IProcessRegistry>()
                .RegisterAsync<GuardedSignalProcess>(engine);
            var runner = scope.ServiceProvider.GetRequiredService<IFlowRunner>();
            var process = await runner.StartAsync(nameof(GuardedSignalProcess));
            processName = Assert.IsType<string>(process.CanonicalName);
        }

        var initial = await ReadStateAsync(processName);
        var subscription = Assert.Single(initial.Subscriptions);
        Assert.Equal("guarded-catch", subscription.Element);
        Assert.Equal("guarded-wait", Assert.Single(initial.Tokens).WaitingAtName);
        var before = await ReadTransitionUidsAsync(processName);
        var initialToken = Assert.Single(initial.Tokens);
        var currentMatch = new EventSubscriptionMatch(subscription.SubscriptionId, FlowConstants.EventSubscriptions.Kind,
            GuardedName, processName, null, "guarded-catch");

        var noRoute = new GuardedSignal(false, Route: false);
        var refused = new GuardedSignal(false);
        var accepted = new GuardedSignal(true);
        foreach (var payload in new[] { noRoute, refused }) {
            await PublishAsync(payload);
            Assert.Equal(SignalDeliveryStatus.ConditionNotMet, MatchedCatches.Result?.Status);
            Assert.Null(MatchedCatches.Result?.Error);
            await AssertRetainedAsync();
        }

        await DeliverAsync(accepted, currentMatch with { Element = "obsolete" });
        Assert.Equal(SignalDeliveryStatus.NoLongerWaiting, MatchedCatches.Result?.Status);
        await AssertRetainedAsync();
        Assert.Empty(_failures.Events);

        await Assert.ThrowsAsync<InvalidArgumentException>(() => DeliverAsync(new Notice("wrong type"), currentMatch));
        Assert.Equal(SignalDeliveryStatus.Failed, MatchedCatches.Result?.Status);
        await AssertRetainedAsync();
        Assert.Single(_failures.Events);

        var executionFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => DeliverAsync(accepted with { Fail = true }, currentMatch));
        Assert.Equal("application decision failed", executionFailure.Message);
        Assert.Equal(SignalDeliveryStatus.Failed, MatchedCatches.Result?.Status);
        await AssertRetainedAsync();
        Assert.Equal(2, _failures.Events.Count);

        await PublishAsync(accepted);
        Assert.Equal(SignalDeliveryStatus.Delivered, MatchedCatches.Result?.Status);
        Assert.Equal(new[] {
            ("catch", noRoute), ("alternate", noRoute),
            ("catch", refused), ("first-gateway", refused), ("second-gateway", refused),
            ("catch", accepted with { Fail = true }), ("first-gateway", accepted with { Fail = true }), ("second-gateway", accepted with { Fail = true }),
            ("catch", accepted), ("first-gateway", accepted), ("second-gateway", accepted),
        }, _guard.Evaluations);
        var completed = await ReadStateAsync(processName);
        Assert.Equal("Completed", completed.Process.State);
        var finalToken = Assert.Single(completed.Tokens);
        Assert.Equal("end", finalToken.StateName);
        Assert.Equal("accepted", finalToken.Annotations["result"]);
        Assert.Empty(completed.Subscriptions);
        var effect = Assert.Single(await ReadEffectsAsync());
        Assert.Equal(("execute", FlowEffectState.Completed), (effect.Task, effect.State));
        var final = await ReadTransitionUidsAsync(processName);
        Assert.Single(final.Except(before));
        await DeliverAsync(accepted, currentMatch);
        Assert.Equal(SignalDeliveryStatus.NoLongerWaiting, MatchedCatches.Result?.Status);
        Assert.Equal(final, await ReadTransitionUidsAsync(processName));

        async Task DeliverAsync(IEvent payload, EventSubscriptionMatch match) {
            await using var scope = Root.CreateAsyncScope();
            await new FlowEventHandler().HandleAsync(payload, [match], new(scope.ServiceProvider));
        }

        async Task AssertRetainedAsync() {
            var retained = await ReadStateAsync(processName);
            Assert.Equal(initial.Process.Timestamp, retained.Process.Timestamp);
            Assert.Equal("Waiting", retained.Process.State);
            var current = Assert.Single(retained.Subscriptions);
            Assert.Equal((subscription.Uid, subscription.Timestamp), (current.Uid, current.Timestamp));
            var token = Assert.Single(retained.Tokens);
            Assert.Equal((initialToken.Uid, initialToken.Timestamp, "guarded-wait"), (token.Uid, token.Timestamp, token.WaitingAtName));
            Assert.Empty(token.Annotations);
            Assert.Empty(await ReadEffectsAsync());
            Assert.Equal(before, await ReadTransitionUidsAsync(processName));
        }

        async Task<List<SchemataFlowEffectIntent>> ReadEffectsAsync() {
            await using var reader = Root.CreateAsyncScope();
            return await reader.ServiceProvider.GetRequiredService<EffectDbContext>().Effects
                .Where(effect => effect.Process == processName).ToListAsync();
        }
    }

    private static HashSet<string> Catch(string name) => new(StringComparer.Ordinal) { name };

    private async Task<(SchemataProcess Process, List<SchemataProcessToken> Tokens, List<SchemataEventSubscription> Subscriptions)>
        ReadStateAsync(string processName) {
        await using var reader = Root.CreateAsyncScope();
        var db = reader.ServiceProvider.GetRequiredService<EventCompositionDbContext>();
        var process = await db.Processes.SingleAsync(row => row.CanonicalName == processName);
        var tokens = await db.Tokens.Where(row => row.Process == processName).ToListAsync();
        var subscriptions = await db.EventSubscriptions.Where(row => row.Target == processName).ToListAsync();
        return (process, tokens, subscriptions);
    }

    private static SchemataEventSubscription AssertWaiting(
        (SchemataProcess Process, List<SchemataProcessToken> Tokens, List<SchemataEventSubscription> Subscriptions) state,
        string element
    ) {
        Assert.Equal("Waiting", state.Process.State);
        var token = Assert.Single(state.Tokens);
        Assert.Equal("Waiting", token.State);
        Assert.Equal(element, token.StateName);
        Assert.Equal(element, token.WaitingAtName);
        var subscription = Assert.Single(state.Subscriptions);
        Assert.Equal($"flow:{state.Process.CanonicalName}:{element}:broadcast", subscription.SubscriptionId);
        Assert.Equal("repeat", subscription.EventType);
        Assert.Null(subscription.Token);
        return subscription;
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Publish_One_Event_Delivers_Once_To_Typed_Handler_Flow_Signal_And_Actor_Forwarder() {
        var definition = $"{nameof(SignalBroadcastProcess)}-{Guid.NewGuid():n}";
        await using (var scope = Root.CreateAsyncScope()) {
            var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
            await registry.RegisterAsync(new() {
                Name           = definition,
                Engine         = FlowConstants.Engines.Bpmn,
                DefinitionType = typeof(SignalBroadcastProcess),
            });
        }

        string processName;
        await using (var scope = Root.CreateAsyncScope()) {
            var runner  = scope.ServiceProvider.GetRequiredService<FlowRunner>();
            var process = await runner.StartAsync(definition, null, CancellationToken.None);
            processName = process.CanonicalName!;
        }

        var @event = new ReviewSignal(processName);
        await PublishAsync(@event);

        Assert.Equal(1, TypedHandler.Calls);
        Assert.Equal(1, MatchedCatches.Calls);
        Assert.Equal(SignalDeliveryStatus.Delivered, MatchedCatches.Result?.Status);

        var token = await ReadSingleTokenAsync(processName);
        Assert.Null(token.WaitingAtName);

        await using var caller = Root.CreateAsyncScope();
        var invocation = caller.ServiceProvider;
        var system     = invocation.GetRequiredService<IActorSystem>();
        var actor      = await system.GetAsync(new("recorder", processName));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal(new[] { @event }, await actor.AskAsync<GetReceived, IReadOnlyList<ReviewSignal>>(invocation, new(), ct: deadline.Token));
    }

    [Fact]
    public async Task Event_Only_Bridge_Cannot_Arm_A_Timer() {
        await using var scope = Root.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
        await registry.RegisterAsync<BpmnDirectTimerBridgeProcess>(FlowConstants.Engines.Bpmn);
        var runner = scope.ServiceProvider.GetRequiredService<FlowRunner>();
        var error = await Assert.ThrowsAsync<FailedPreconditionException>(() => runner.StartAsync(nameof(BpmnDirectTimerBridgeProcess)).AsTask());
        Assert.Contains("timer-catch", error.Message);
        Assert.Contains("Timer", error.Message);
        var processes = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>();
        Assert.False(await processes.AnyAsync(q => q.Where(p => p.DefinitionName == nameof(BpmnDirectTimerBridgeProcess))));
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Propagate_Signal_Delivery_Failure_Instead_Of_Faking_Publish_Success() {
        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddSingleton<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>>(
            new FailingMatchedCatchHandler());
        await using var root  = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();

        var handler = new FlowEventHandler();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(new ReviewSignal("key"),
            [new("flow:processes/one:signal:broadcast", FlowConstants.EventSubscriptions.Kind, "broadcast-signal", "processes/one", null, "signal")],
            new AdviceContext(scope.ServiceProvider), CancellationToken.None));
        Assert.Equal("delivery failed", ex.Message);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Publish_With_Correlation_Delivers_Through_Matching_Subscription_Filter_Only() {
        var definition = $"{nameof(SignalBroadcastProcess)}-{Guid.NewGuid():n}";
        await using (var scope = Root.CreateAsyncScope()) {
            var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
            await registry.RegisterAsync(new() {
                Name           = definition,
                Engine         = FlowConstants.Engines.Bpmn,
                DefinitionType = typeof(SignalBroadcastProcess),
            });
        }

        string processName;
        await using (var scope = Root.CreateAsyncScope()) {
            var runner  = scope.ServiceProvider.GetRequiredService<FlowRunner>();
            var process = await runner.StartAsync(definition, null, CancellationToken.None);
            processName = process.CanonicalName!;
        }

        await using (var scope = Root.CreateAsyncScope()) {
            var db  = scope.ServiceProvider.GetRequiredService<EventCompositionDbContext>();
            var row = await db.EventSubscriptions.SingleAsync(r => r.Target == processName);
            row.CorrelationFilter = new() { ["order"] = "o-1" };
            await db.SaveChangesAsync();
        }

        await PublishAsync(new ReviewSignal(processName), new Dictionary<string, string> { ["order"] = "o-2" });

        Assert.Equal(0, MatchedCatches.Calls);
        Assert.Equal("signal-catch", (await ReadSingleTokenAsync(processName)).WaitingAtName);

        await PublishAsync(new ReviewSignal(processName), new Dictionary<string, string> { ["order"] = "o-1" });

        Assert.Equal(1, MatchedCatches.Calls);
        Assert.Equal(SignalDeliveryStatus.Delivered, MatchedCatches.Result?.Status);
        Assert.Null((await ReadSingleTokenAsync(processName)).WaitingAtName);
    }

    private async Task PublishAsync<TEvent>(TEvent @event, IReadOnlyDictionary<string, string>? correlation = null)
        where TEvent : IEvent {
        await using var scope = Root.CreateAsyncScope();
        var             bus   = scope.ServiceProvider.GetRequiredService<IEventBus>();
        if (correlation is null) {
            await bus.PublishAsync(@event);
        } else {
            await bus.PublishAsync(@event, correlation);
        }
    }

    private async Task<SchemataProcessToken> ReadSingleTokenAsync(string processName) {
        await using var scope  = Root.CreateAsyncScope();
        var             tokens = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>();
        var             token  = await tokens.FirstOrDefaultAsync(q => q.Where(t => t.Process == processName));
        Assert.NotNull(token);
        return token;
    }

    private async Task<List<SchemataProcessToken>> ReadTokensAsync(string processName) {
        await using var scope  = Root.CreateAsyncScope();
        var             tokens = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>();
        return await tokens.ListAsync(q => q.Where(t => t.Process == processName)).ToListAsync();
    }

    private async Task<HashSet<Guid>> ReadTransitionUidsAsync(string processName) {
        await using var scope       = Root.CreateAsyncScope();
        var             transitions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>();
        var             rows        = await transitions.ListAsync(q => q.Where(t => t.Process == processName)).ToListAsync();
        return rows.Select(r => r.Uid).ToHashSet();
    }

    public sealed class CorrelatedMessageProcess : ProcessDefinition
    {
        public CorrelatedMessageProcess() {
            var message  = new Message { Name = ApprovalName };
            var start    = new StartEvent { Name = "start" };
            var approval = new FlowEvent { Name = "approval", Position = EventPosition.IntermediateCatch, Definition = message };
            var end      = new EndEvent { Name = "end" };
            Elements.AddRange([start, approval, end]);
            Messages.Add(message);
            Flows.Add(new() { Source = start, Target    = approval });
            Flows.Add(new() { Source = approval, Target = end });
        }
    }

    public sealed record GuardedSignal(bool Accept, bool Route = true, bool Fail = false) : IEvent;

    private sealed class GuardProbe
    {
        public List<(string Stage, GuardedSignal Payload)> Evaluations { get; } = [];
    }

    public sealed class GuardedSignalProcess : ProcessDefinition
    {
        public GuardedSignalProcess() {
            var signal = new Signal<GuardedSignal> { Name = GuardedName };
            var start = new StartEvent { Name = "start" };
            var gateway = new EventBasedGateway { Name = "guarded-wait" };
            var caught = new FlowEvent { Name = "guarded-catch", Position = EventPosition.IntermediateCatch, Definition = signal };
            var first = new ExclusiveGateway { Name = "first-gateway" };
            var second = new ExclusiveGateway { Name = "second-gateway" };
            var alternate = new EndEvent { Name = "alternate" };
            var end = new EndEvent { Name = "end" };
            var execute = new ProcedureTask<GuardedSignal> {
                Name = "execute",
                Body = (context, _, _) => {
                    context.Token.Annotations["result"] = "accepted";
                    return ValueTask.CompletedTask;
                },
            };
            Elements.AddRange([start, gateway, caught, first, second, alternate, execute, end]);
            Flows.AddRange([
                new() { Source = start, Target = gateway },
                new() { Source = gateway, Target = caught },
                new() { Source = caught, Target = first, Condition = Guard("catch", payload => payload.Route) },
                new() { Source = caught, Target = alternate, Condition = Guard("alternate", payload => payload.Accept && !payload.Route) },
                new() { Source = first, Target = second, Condition = Guard(first.Name, payload => payload.Route) },
                new() { Source = second, Target = execute, Condition = Guard(second.Name, payload => payload.Fail
                    ? throw new InvalidOperationException("application decision failed")
                    : payload.Accept) },
                new() { Source = execute, Target = end },
            ]);
        }

        private static LambdaConditionExpression Guard(string stage, Func<GuardedSignal, bool> predicate) => new() {
            Lambda = condition => {
                var payload = Assert.IsType<GuardedSignal>(condition.Payload);
                condition.Execution.Services.GetRequiredService<GuardProbe>().Evaluations.Add((stage, payload));
                return new(predicate(payload));
            },
        };
    }

    public sealed class RepeatedSignalProcess : ProcessDefinition
    {
        public RepeatedSignalProcess() {
            var signal = new Signal { Name = RepeatName };
            var start  = new StartEvent { Name = "start" };
            var first  = new FlowEvent { Name = "first", Position = EventPosition.IntermediateCatch, Definition = signal };
            var second = new FlowEvent { Name = "second", Position = EventPosition.IntermediateCatch, Definition = signal };
            var end    = new EndEvent { Name = "end" };
            Elements.AddRange([start, first, second, end]);
            Signals.Add(signal);
            Flows.Add(new() { Source = start, Target  = first });
            Flows.Add(new() { Source = first, Target  = second });
            Flows.Add(new() { Source = second, Target = end });
        }
    }

    public sealed class ReroutedGatewayWithEventSubProcess : ProcessDefinition
    {
        public ReroutedGatewayWithEventSubProcess() {
            var reroute     = new Signal { Name = RerouteName };
            var escape      = new Signal { Name = "escape" };
            var start       = new StartEvent { Name = "start" };
            var scope       = new EmbeddedSubProcess { Name = "scope" };
            var innerStart  = new StartEvent { Name = "inner-start" };
            var gateway     = new EventBasedGateway { Name = "gw" };
            var catchMain   = new FlowEvent { Name = "catch-reroute", Position = EventPosition.IntermediateCatch, Definition = reroute };
            var catchEscape = new FlowEvent { Name = "catch-escape", Position = EventPosition.IntermediateCatch, Definition = escape };
            var afterEscape = new UserTask { Name = "after-escape" };
            var innerEnd    = new EndEvent { Name = "inner-end" };
            var end         = new EndEvent { Name = "end" };

            var eventSub      = new EventSubProcess { Name = "ev-sub" };
            var eventSubStart = new FlowEvent { Name = "ev-sub-start", Position = EventPosition.Start, Definition = reroute, Interrupting = true };
            var eventSubEnd   = new EndEvent { Name = "ev-sub-end" };
            eventSub.Children.AddRange([eventSubStart, eventSubEnd]);
            eventSub.ChildFlows.Add(new() { Source = eventSubStart, Target = eventSubEnd });

            scope.Children.AddRange([innerStart, gateway, catchMain, catchEscape, afterEscape, innerEnd, eventSub]);
            scope.ChildFlows.AddRange([
                new() { Source = innerStart, Target  = gateway },
                new() { Source = gateway, Target     = catchMain },
                new() { Source = gateway, Target     = catchEscape },
                new() { Source = catchMain, Target   = innerEnd },
                new() { Source = catchEscape, Target = afterEscape },
                new() { Source = afterEscape, Target = innerEnd },
            ]);

            Elements.AddRange([start, scope, end]);
            Signals.AddRange([reroute, escape]);
            Flows.AddRange([
                new() { Source = start, Target = scope },
                new() { Source = scope, Target = end },
            ]);
        }
    }

    public sealed class DetachedBoundaryProcess : ProcessDefinition
    {
        public DetachedBoundaryProcess() {
            var sig       = new Signal { Name = BoundaryName };
            var start     = new StartEvent { Name = "start" };
            var hostFirst = new UserTask { Name = "host-first" };
            var bFirst    = new FlowEvent { Name = "boundary-first", Position = EventPosition.Boundary, AttachedTo = hostFirst, Definition = sig, Interrupting = true };
            var hostSec   = new UserTask { Name = "host-second" };
            var bSecond   = new FlowEvent { Name = "boundary-second", Position = EventPosition.Boundary, AttachedTo = hostSec, Definition = sig, Interrupting = true };
            var end       = new EndEvent { Name = "end" };

            Elements.AddRange([start, hostFirst, bFirst, hostSec, bSecond, end]);
            Signals.Add(sig);
            Flows.AddRange([
                new() { Source = start, Target     = hostFirst },
                new() { Source = hostFirst, Target = hostSec },
                new() { Source = hostSec, Target   = end },
                new() { Source = bFirst, Target    = end },
                new() { Source = bSecond, Target   = end },
            ]);
        }
    }

    public sealed record Notice(string Id) : IEvent;

    public sealed record RepeatSignal : IEvent;

    public sealed record RerouteNotice : IEvent;

    public sealed record BoundaryNotice : IEvent;

    public sealed record ReviewSignal(string ProcessKey) : IEvent;

    public sealed record GetReceived : IRequest<IReadOnlyList<ReviewSignal>>;

    public sealed class ReviewSignalRoute : IEventActorRoute<ReviewSignal>
    {
        public ActorId? Resolve(ReviewSignal @event) => new("recorder", @event.ProcessKey);
    }

    public sealed class CompositionRecorderActor : IActor
    {
        private readonly List<ReviewSignal> _received = [];

        public ValueTask OnStartedAsync(IActorContext ctx) => ValueTask.CompletedTask;

        public async ValueTask OnReceiveAsync(IActorContext ctx, Envelope envelope) {
            switch (envelope.Payload) {
                case GetReceived:
                    await ctx.ReplyAsync<IReadOnlyList<ReviewSignal>>(_received.ToArray());
                    break;
                case ReviewSignal signal:
                    _received.Add(signal);
                    break;
            }
        }

        public ValueTask OnStoppedAsync(IActorContext ctx) => ValueTask.CompletedTask;

        public ValueTask<bool> OnFailedAsync(IActorContext ctx, Exception ex) => ValueTask.FromResult(true);
    }

    public sealed class RecordingSignalHandler : IEventHandler<ReviewSignal>
    {
        public int Calls;

        public Task HandleAsync(ReviewSignal @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class ProcessFailureRecorder : IEventHandler<ProcessFailedEvent>
    {
        public ConcurrentQueue<ProcessFailedEvent> Events { get; } = new();

        public Task HandleAsync(ProcessFailedEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            Events.Enqueue(@event);
            return Task.CompletedTask;
        }
    }

    public sealed class CountingMatchAdvisor : IRequestPipelineAdvisor<DeliverMatchedCatchRequest, SignalDeliveryResult>
    {
        public int Order => 0;

        public int Calls;

        public SignalDeliveryResult? Result;

        public async Task<SignalDeliveryResult> AdviseAsync(
            AdviceContext                                    ctx,
            DeliverMatchedCatchRequest                       request,
            RequestHandlerContinuation<SignalDeliveryResult> next,
            CancellationToken                                ct
        ) {
            Calls++;
            Result = await next(ct);
            return Result;
        }
    }

    private sealed class SubscriptionWriteVeto(EventCompositionShould fixture, Operations operation)
        : IRepositoryAddAdvisor<SchemataEventSubscription>, IRepositoryUpdateAdvisor<SchemataEventSubscription>,
          IRepositoryRemoveAdvisor<SchemataEventSubscription>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataEventSubscription> repository,
            SchemataEventSubscription entity, MutationOptions options, CancellationToken ct) =>
            Task.FromResult(fixture._vetoedOperation == operation ? AdviseResult.Block : AdviseResult.Continue);
    }

    private sealed class SuspendingConsumeAdvisor : IEventConsumeAdvisor
    {
        private string?                                            _eventType;
        private Func<IReadOnlyList<EventSubscriptionMatch>, Task>? _onEnter;

        public int Order => 0;

        public void Arm(string eventType, Func<IReadOnlyList<EventSubscriptionMatch>, Task> onEnter) {
            _eventType = eventType;
            _onEnter   = onEnter;
        }

        public void Clear() {
            _eventType = null;
            _onEnter   = null;
        }

        public async Task<AdviseResult> AdviseAsync(AdviceContext ctx, EventContext eventContext, IReadOnlyList<EventSubscriptionMatch> matches, CancellationToken ct = default) {
            var target = _eventType;
            var hook   = _onEnter;
            if (target is not null && hook is not null && string.Equals(eventContext.EventType, target, StringComparison.Ordinal)) {
                await hook(matches);
            }

            return AdviseResult.Continue;
        }
    }


    private sealed class FailingMatchedCatchHandler : IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>
    {
        public Task<SignalDeliveryResult> HandleAsync(DeliverMatchedCatchRequest request, AdviceContext context, CancellationToken ct) {
            return Task.FromResult(
                new SignalDeliveryResult(
                    request.ProcessCanonicalName,
                    SignalDeliveryStatus.Failed,
                    new InvalidOperationException("delivery failed")));
        }
    }

    private sealed class EffectDbContext(DbContextOptions<EffectDbContext> options) : DbContext(options)
    {
        public DbSet<SchemataFlowEffectIntent> Effects => Set<SchemataFlowEffectIntent>();
    }

    public sealed class EventCompositionDbContext(DbContextOptions<EventCompositionDbContext> options) : DbContext(options)
    {
        public DbSet<SchemataProcess>             Processes          { get; set; } = null!;
        public DbSet<SchemataProcessToken>        Tokens             { get; set; } = null!;
        public DbSet<SchemataProcessTransition>   Transitions        { get; set; } = null!;
        public DbSet<SchemataProcessSource>       Sources            { get; set; } = null!;
        public DbSet<SchemataProcessCompensation> Compensations      { get; set; } = null!;
        public DbSet<SchemataProcessParticipant>  Participants       { get; set; } = null!;
        public DbSet<SchemataEventSubscription>   EventSubscriptions { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder) {
            modelBuilder.Entity<SchemataProcess>().Ignore(process => process.DisplayNames);
            modelBuilder.Entity<SchemataProcess>().Ignore(process => process.Descriptions);
        }
    }
}
