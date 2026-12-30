using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Event.Foundation.Entities;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Flow.Bpmn;
using Schemata.Flow.Event.Handlers;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Event.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class FlowSignalUniquenessShould
{
    private static Mock<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>> RuntimeWithRepeatedTransition() {
        var engine  = new BpmnEngine<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>();
        var runtime = new Mock<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>>();
        runtime.SetupGet(value => value.EngineName).Returns(engine.EngineName);
        runtime.SetupGet(value => value.Capabilities).Returns(engine.Capabilities);
        runtime.Setup(value => value.StartAsync(It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                It.IsAny<FlowExecutionContext>(), It.IsAny<CancellationToken>()))
            .Returns((ProcessDefinition definition, SchemataProcess process, FlowExecutionContext execution, CancellationToken ct) =>
                StartAsync(definition, process, execution, ct));
        runtime.Setup(value => value.AdvanceAsync(It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                It.IsAny<IReadOnlyList<SchemataProcessToken>>(), It.IsAny<FlowExecutionContext>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns<ProcessDefinition, SchemataProcess, IReadOnlyList<SchemataProcessToken>,
                FlowExecutionContext, string?, CancellationToken>(engine.AdvanceAsync);
        runtime.Setup(value => value.FindTriggerTargetsAsync(It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                It.IsAny<IReadOnlyList<SchemataProcessToken>>(), It.IsAny<FlowExecutionContext>(),
                It.IsAny<IEventDefinition>(), It.IsAny<CancellationToken>()))
            .Returns<ProcessDefinition, SchemataProcess, IReadOnlyList<SchemataProcessToken>,
                FlowExecutionContext, IEventDefinition, CancellationToken>(engine.FindTriggerTargetsAsync);
        runtime.Setup(value => value.TriggerAsync(It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                It.IsAny<IReadOnlyList<SchemataProcessToken>>(), It.IsAny<FlowExecutionContext>(),
                It.IsAny<IEventDefinition>(), It.IsAny<IReadOnlyList<(FlowTriggerTarget, object?)>>(), It.IsAny<CancellationToken>()))
            .Returns<ProcessDefinition, SchemataProcess, IReadOnlyList<SchemataProcessToken>,
                FlowExecutionContext, IEventDefinition, IReadOnlyList<(FlowTriggerTarget, object?)>, CancellationToken>(engine.TriggerAsync);
        return runtime;

        async ValueTask<ProcessSnapshot> StartAsync(ProcessDefinition definition, SchemataProcess process,
            FlowExecutionContext execution, CancellationToken ct) {
            var snapshot = await engine.StartAsync(definition, process, execution, ct);
            var move     = snapshot.Transitions.First(transition => transition.Token is not null);
            return new() {
                Process              = snapshot.Process,
                Tokens               = snapshot.Tokens,
                CompensationBindings = snapshot.CompensationBindings,
                Transitions = [..snapshot.Transitions, new() {
                    Process = move.Process, Token = move.Token, Previous = move.Posterior, Posterior = move.Posterior,
                    Kind = TransitionKind.Move, Event = "Ready",
                }],
            };
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Share_A_Signal_Subscription_Without_Losing_Message_Tokens_Or_Transitions(bool linq, bool acrossTransactions) {
        var observed       = new List<Guid>();
        var advised        = new List<string>();
        var failAfterCatch = false;
        var advisor        = new Mock<IFlowTransitionAdvisor>();
        advisor.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<FlowTransitionContext>(), It.IsAny<CancellationToken>()))
            .Callback<AdviceContext, FlowTransitionContext, CancellationToken>((_, context, _) => advised.Add(context.Token.CanonicalName))
            .ReturnsAsync(AdviseResult.Continue);
        var observer = new Mock<IProcessLifecycleObserver>();
        observer.Setup(value => value.OnTransitionedAsync(It.IsAny<SchemataProcess>(),
                It.IsAny<SchemataProcessTransition>(), It.IsAny<CancellationToken>()))
            .Callback<SchemataProcess, SchemataProcessTransition, CancellationToken>((_, transition, _) => observed.Add(transition.Uid))
            .Returns(Task.CompletedTask);
        var lateFailingCatch = new Mock<IFlowCatchHandler>();
        lateFailingCatch.Setup(h => h.Handles(It.IsAny<FlowCatchKind>())).Returns(false);
        lateFailingCatch.Setup(h => h.ArmAsync(It.IsAny<FlowTransitionContext>(), It.IsAny<CancellationToken>()))
                        .Returns(() => failAfterCatch
                            ? ValueTask.FromException(new InvalidOperationException("rollback probe"))
                            : ValueTask.CompletedTask);

        void Configure(IServiceCollection services) {
            services.AddScoped<IEventSubscriptionSource, RepositoryEventSubscriptionSource>();
            services.AddScoped<IFlowCatchHandler, FlowEventCatchHandler>();
            services.AddSingleton<IRepositoryAddAdvisor<SchemataEventSubscription>, NarrowSharedSignal>();
            services.AddSingleton(lateFailingCatch.Object);
            services.AddSingleton(observer.Object);
            services.AddSingleton(advisor.Object);
            services.AddKeyedSingleton(FlowConstants.Engines.Bpmn, RuntimeWithRepeatedTransition().Object);
        }

        var ef       = new EfCoreFlowFixture { ConfigureServices = Configure };
        var linqToDb = new LinqToDbFlowFixture { ConfigureServices = Configure };
        IFlowIntegrationFixture fixture = linq ? linqToDb : ef;
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        try {
            using var scope    = fixture.CreateScope();
            var       registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
            var definitionName = acrossTransactions ? nameof(SplitSharedCatches) : nameof(SharedCatches);
            if (acrossTransactions) await registry.RegisterAsync<SplitSharedCatches>(FlowConstants.Engines.Bpmn);
            else await registry.RegisterAsync<SharedCatches>(FlowConstants.Engines.Bpmn);
            var runner = scope.ServiceProvider.GetRequiredService<IFlowRunner<SchemataProcess, SchemataProcessToken>>();

            // Rollback on arm leaves zero persisted subscription rows.
            failAfterCatch = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => runner.StartAsync(definitionName).AsTask());
            failAfterCatch = false;
            using (var checkRollback = fixture.CreateScope()) {
                var allSubs = await checkRollback.ServiceProvider.GetRequiredService<IRepository<SchemataEventSubscription>>()
                    .ListAsync<SchemataEventSubscription>(null).ToListAsync();
                Assert.Empty(allSubs);
                Assert.Empty(await checkRollback.ServiceProvider.GetRequiredService<IRepository<SchemataProcess>>()
                    .ListAsync<SchemataProcess>(null).ToListAsync());
                Assert.Empty(await checkRollback.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>()
                    .ListAsync<SchemataProcessToken>(null).ToListAsync());
            }

            // Reset transition/observer captures from the rolled-back start before running the main assertion.
            observed.Clear();
            advised.Clear();

            var process     = await runner.StartAsync(definitionName);
            var processName = Assert.IsType<string>(process.CanonicalName);

            using (var reader = fixture.CreateScope()) {
                var transitions = await reader.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>()
                    .ListAsync(q => q.Where(row => row.Process == processName)).ToListAsync();
                var repeated = Assert.Single(transitions, row => row.Event == "Ready");
                Assert.Equal(2, transitions.Count(row => row.Token == repeated.Token));
                Assert.Equal(transitions.Select(row => row.Uid).Order(), observed.Order());
                Assert.Equal(transitions.Select(row => row.Token).OfType<string>().Order(), advised.Order());
            }

            Guid? initialSignal = null;
            if (acrossTransactions) {
                using var setup = fixture.CreateScope();
                var signalBeforeJoin = Assert.Single(await SubscriptionsAsync(processName), row => row.EventType == "shared-signal");
                initialSignal = signalBeforeJoin.Uid;
                signalBeforeJoin.Element = "stale-element";
                var subscriptionMutation = setup.ServiceProvider.GetRequiredService<IResourceMutation<SchemataEventSubscription>>();
                Assert.Equal(MutationResult.Applied, await subscriptionMutation.UpdateAsync(signalBeforeJoin));

                var joining = Assert.Single(await TokensAsync(processName), row => row.StateName == "hold");
                await runner.CompleteAsync(process, joining.CanonicalName, null, default);
            }

            var subscriptions = await SubscriptionsAsync(processName);
            var signal        = Assert.Single(subscriptions, row => row.EventType == "shared-signal");
            Assert.Equal(FlowConstants.EventSubscriptions.Kind, signal.Kind);
            Assert.Equal("signal", signal.Element);
            Assert.Null(signal.Token);
            if (initialSignal is { } uid) Assert.Equal(uid, signal.Uid);
            Assert.NotNull(signal.CorrelationFilter);
            Assert.Equal("o-1", signal.CorrelationFilter["order"]);
            await AssertSignalFilterAsync(signal.SubscriptionId);

            var messages = subscriptions.Where(row => row.EventType == "private-message").ToArray();
            Assert.Equal(2, messages.Length);
            var firstToken  = Assert.IsType<string>(messages[0].Token);
            var secondToken = Assert.IsType<string>(messages[1].Token);
            Assert.NotEqual(firstToken, secondToken);
            Assert.All(messages, row => {
                Assert.Equal(FlowConstants.EventSubscriptions.Kind, row.Kind);
                Assert.Equal("message", row.Element);
                Assert.NotNull(row.CorrelationFilter);
                Assert.Equal(processName, row.CorrelationFilter[FlowConstants.EventSubscriptions.ProcessKey]);
                Assert.Equal(row.Token, row.CorrelationFilter[FlowConstants.EventSubscriptions.TokenKey]);
            });

            // Verify actual dynamic source projection matches each message token independently.
            using (var matcherScope = fixture.CreateScope()) {
                var source = matcherScope.ServiceProvider.GetRequiredService<IEventSubscriptionSource>();
                var matchScope = new EventConsumptionScope("test", new HashSet<string>(StringComparer.Ordinal) { FlowConstants.EventSubscriptions.Kind });
                var projected = await source.MatchAsync(matchScope, "private-message", new Dictionary<string, string>(StringComparer.Ordinal) {
                    [FlowConstants.EventSubscriptions.ProcessKey] = processName,
                    [FlowConstants.EventSubscriptions.TokenKey]   = firstToken,
                });
                var single = Assert.Single(projected);
                Assert.Equal(processName, single.Target);
                Assert.Equal(firstToken, single.Token);
                Assert.Equal("message", single.Element);
            }

            var handler = scope.ServiceProvider.GetRequiredService<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>>();
            var advice  = new AdviceContext(scope.ServiceProvider);

            // Rollback on remove preserves all existing subscription rows in the database.
            failAfterCatch = true;
            var failedRemoval = await handler.HandleAsync(new(processName, "private-message", new object(), firstToken, new HashSet<string> { "message" }), advice, default);
            failAfterCatch = false;
            Assert.Equal(SignalDeliveryStatus.Failed, failedRemoval.Status);
            Assert.Equal(3, (await SubscriptionsAsync(processName)).Count);
            Assert.Equal(2, (await TokensAsync(processName)).Count(row => row.WaitingAtName == "wait"));

            var first = await handler.HandleAsync(new(processName, "private-message", new object(), firstToken, new HashSet<string> { "message" }), advice, default);
            Assert.True(first.Status == SignalDeliveryStatus.Delivered, first.Error?.ToString());
            subscriptions = await SubscriptionsAsync(processName);
            Assert.Equal(signal.Uid, Assert.Single(subscriptions, row => row.EventType == "shared-signal").Uid);
            await AssertSignalFilterAsync(signal.SubscriptionId);
            Assert.Equal(secondToken, Assert.Single(subscriptions, row => row.EventType == "private-message").Token);

            var second = await handler.HandleAsync(new(processName, "shared-signal", new object(), null, new HashSet<string> { "signal" }), advice, default);
            Assert.True(second.Status == SignalDeliveryStatus.Delivered, second.Error?.ToString());
            Assert.Empty(await SubscriptionsAsync(processName));
        } finally {
            await lifetime.DisposeAsync();
        }

        async Task<List<SchemataProcessToken>> TokensAsync(string process) {
            using var reader = fixture.CreateScope();
            return await reader.ServiceProvider.GetRequiredService<IRepository<SchemataProcessToken>>()
                .ListAsync(query => query.Where(row => row.Process == process)).ToListAsync();
        }

        async Task AssertSignalFilterAsync(string subscriptionId) {
            using var reader = fixture.CreateScope();
            var source = reader.ServiceProvider.GetRequiredService<IEventSubscriptionSource>();
            var matching = new EventConsumptionScope("test", new HashSet<string>(StringComparer.Ordinal) { FlowConstants.EventSubscriptions.Kind });
            Assert.Empty(await source.MatchAsync(matching, "shared-signal", new Dictionary<string, string> { ["order"] = "o-2" }));
            var match = Assert.Single(await source.MatchAsync(matching, "shared-signal", new Dictionary<string, string> { ["order"] = "o-1" }));
            Assert.Equal(subscriptionId, match.SubscriptionId);
            Assert.Equal("signal", match.Element);
        }

        async Task<List<SchemataEventSubscription>> SubscriptionsAsync(string process) {
            using var reader     = fixture.CreateScope();
            var       repository = reader.ServiceProvider.GetRequiredService<IRepository<SchemataEventSubscription>>();
            return await repository.ListAsync(q => q.Where(row => row.Target == process)).ToListAsync();
        }
    }

    private sealed class NarrowSharedSignal : IRepositoryAddAdvisor<SchemataEventSubscription>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataEventSubscription> repository,
            SchemataEventSubscription entity, MutationOptions options, CancellationToken ct) {
            if (entity.EventType == "shared-signal") entity.CorrelationFilter = new(StringComparer.Ordinal) { ["order"] = "o-1" };
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    public sealed class SplitSharedCatches : SharedCatches
    {
        public SplitSharedCatches() {
            var outgoing = Flows.Single(flow => flow.Source.Name == "route-b");
            var gateway = outgoing.Target;
            var hold = new UserTask { Name = "hold" };
            Elements.Add(hold);
            outgoing.Target = hold;
            Flows.Add(new() { Source = hold, Target = gateway });
        }
    }

}
