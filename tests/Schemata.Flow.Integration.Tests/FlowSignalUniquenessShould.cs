using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Event.Skeleton.Entities;
using Schemata.Flow.Bpmn;
using Schemata.Flow.Event.Handlers;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Messaging.Skeleton;
using Xunit;

namespace Schemata.Flow.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class FlowSignalUniquenessShould
{
    private static Mock<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>> RuntimeWithRepeatedTransition() {
        var engine = new BpmnEngine<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>();
        var runtime = new Mock<IFlowRuntime<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>>();
        runtime.SetupGet(value => value.EngineName).Returns(engine.EngineName);
        runtime.SetupGet(value => value.Capabilities).Returns(engine.Capabilities);
        runtime.Setup(value => value.StartAsync(It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                It.IsAny<FlowExecutionContext>(), It.IsAny<CancellationToken>()))
            .Returns((ProcessDefinition definition, SchemataProcess process, FlowExecutionContext execution, CancellationToken ct) =>
                StartAsync(definition, process, execution, ct));
        runtime.Setup(value => value.FindTriggerTargetsAsync(It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                It.IsAny<IReadOnlyList<SchemataProcessToken>>(), It.IsAny<FlowExecutionContext>(),
                It.IsAny<IEventDefinition>(), It.IsAny<CancellationToken>()))
            .Returns<ProcessDefinition, SchemataProcess, IReadOnlyList<SchemataProcessToken>,
                FlowExecutionContext, IEventDefinition, CancellationToken>(engine.FindTriggerTargetsAsync);
        runtime.Setup(value => value.TriggerAsync(It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(),
                It.IsAny<IReadOnlyList<SchemataProcessToken>>(), It.IsAny<FlowExecutionContext>(),
                It.IsAny<IEventDefinition>(), It.IsAny<object?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns<ProcessDefinition, SchemataProcess, IReadOnlyList<SchemataProcessToken>,
                FlowExecutionContext, IEventDefinition, object?, string?, CancellationToken>(engine.TriggerAsync);
        return runtime;

        async ValueTask<ProcessSnapshot> StartAsync(ProcessDefinition definition, SchemataProcess process,
            FlowExecutionContext execution, CancellationToken ct) {
            var snapshot = await engine.StartAsync(definition, process, execution, ct);
            var move = snapshot.Transitions.First(transition => transition.Token is not null);
            return new() {
                Process = snapshot.Process,
                Tokens = snapshot.Tokens,
                CompensationBindings = snapshot.CompensationBindings,
                Transitions = [..snapshot.Transitions, new() {
                    Process = move.Process, Token = move.Token, Previous = move.Posterior, Posterior = move.Posterior,
                    Kind = TransitionKind.Move, Event = "Ready",
                }],
            };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Share_A_Signal_Subscription_Without_Losing_Message_Tokens_Or_Transitions(bool linq) {
        var observed = new List<Guid>();
        var advised = new List<string>();
        var advisor = new Mock<IFlowTransitionAdvisor>();
        advisor.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<FlowTransitionContext>(), It.IsAny<CancellationToken>()))
            .Callback<AdviceContext, FlowTransitionContext, CancellationToken>((_, context, _) => advised.Add(context.Token.CanonicalName))
            .ReturnsAsync(AdviseResult.Continue);
        var observer = new Mock<IProcessLifecycleObserver>();
        observer.Setup(value => value.OnTransitionedAsync(It.IsAny<SchemataProcess>(),
                It.IsAny<SchemataProcessTransition>(), It.IsAny<CancellationToken>()))
            .Callback<SchemataProcess, SchemataProcessTransition, CancellationToken>((_, transition, _) => observed.Add(transition.Uid))
            .Returns(Task.CompletedTask);

        void Configure(IServiceCollection services) {
            services.AddScoped<IFlowCatchHandler, FlowEventCatchHandler>();
            services.AddSingleton(observer.Object);
            services.AddSingleton(advisor.Object);
            services.AddKeyedSingleton(FlowConstants.Engines.Bpmn, RuntimeWithRepeatedTransition().Object);
        }

        var ef = new EfCoreFlowFixture { ConfigureServices = Configure };
        var linqToDb = new LinqToDbFlowFixture { ConfigureServices = Configure };
        IFlowIntegrationFixture fixture = linq ? linqToDb : ef;
        var lifetime = (IAsyncLifetime)fixture;
        await lifetime.InitializeAsync();
        try {
            using var scope = fixture.CreateScope();
            var registry = scope.ServiceProvider.GetRequiredService<IProcessRegistry>();
            await registry.RegisterAsync<SharedCatches>(FlowConstants.Engines.Bpmn);
            var runner = scope.ServiceProvider.GetRequiredService<IFlowRunner>();
            var process = await runner.StartAsync(nameof(SharedCatches));
            var processName = Assert.IsType<string>(process.CanonicalName);

            using (var reader = fixture.CreateScope()) {
                var transitions = await reader.ServiceProvider.GetRequiredService<IRepository<SchemataProcessTransition>>()
                    .ListAsync(q => q.Where(row => row.Process == processName)).ToListAsync();
                var repeated = Assert.Single(transitions, row => row.Event == "Ready");
                Assert.Equal(2, transitions.Count(row => row.Token == repeated.Token));
                Assert.Equal(transitions.Select(row => row.Uid).Order(), observed.Order());
                Assert.Equal(transitions.Select(row => row.Token).OfType<string>().Order(), advised.Order());
            }

            var subscriptions = await SubscriptionsAsync(processName);
            var signal = Assert.Single(subscriptions, row => row.EventType == "shared-signal");
            Assert.Null(signal.Token);
            var messages = subscriptions.Where(row => row.EventType == "private-message").ToArray();
            Assert.Equal(2, messages.Length);
            var firstToken = Assert.IsType<string>(messages[0].Token);
            var secondToken = Assert.IsType<string>(messages[1].Token);
            Assert.NotEqual(firstToken, secondToken);
            Assert.All(messages, row => Assert.Equal(processName, row.CorrelationKey));

            var handler = scope.ServiceProvider.GetRequiredService<IRequestHandler<DeliverSignalRequest, SignalDeliveryResult>>();
            var advice = new AdviceContext(scope.ServiceProvider);
            var first = await handler.HandleAsync(new(processName, "shared-signal", null, firstToken, null), advice, default);
            Assert.True(first.Status == SignalDeliveryStatus.Delivered, first.Error?.ToString());
            subscriptions = await SubscriptionsAsync(processName);
            Assert.Equal(signal.Uid, Assert.Single(subscriptions, row => row.EventType == "shared-signal").Uid);
            Assert.Equal(secondToken, Assert.Single(subscriptions, row => row.EventType == "private-message").Token);

            var second = await handler.HandleAsync(new(processName, "shared-signal", null, secondToken, null), advice, default);
            Assert.True(second.Status == SignalDeliveryStatus.Delivered, second.Error?.ToString());
            Assert.Empty(await SubscriptionsAsync(processName));
        } finally {
            await lifetime.DisposeAsync();
        }

        async Task<List<SchemataEventSubscription>> SubscriptionsAsync(string process) {
            using var reader = fixture.CreateScope();
            var repository = reader.ServiceProvider.GetRequiredService<IRepository<SchemataEventSubscription>>();
            return await repository.ListAsync(q => q.Where(row => row.Target == process)).ToListAsync();
        }
    }

    public sealed class SharedCatches : ProcessDefinition
    {
        public SharedCatches() {
            var start = new StartEvent { Name = "start" };
            var fork = new ParallelGateway { Name = "fork" };
            var routeA = new ExclusiveGateway { Name = "route-a" };
            var routeB = new ExclusiveGateway { Name = "route-b" };
            var gateway = new EventBasedGateway { Name = "wait" };
            var signal = new Signal { Name = "shared-signal" };
            var message = new Message { Name = "private-message" };
            var signalCatch = new FlowEvent { Name = "signal", Position = EventPosition.IntermediateCatch, Definition = signal };
            var messageCatch = new FlowEvent { Name = "message", Position = EventPosition.IntermediateCatch, Definition = message };
            var end = new EndEvent { Name = "end" };

            Elements.AddRange([start, fork, routeA, routeB, gateway, signalCatch, messageCatch, end]);
            Signals.Add(signal);
            Messages.Add(message);
            Flows.AddRange([
                new() { Source = start, Target = fork },
                new() { Source = fork, Target = routeA },
                new() { Source = fork, Target = routeB },
                new() { Source = routeA, Target = gateway, IsDefault = true },
                new() { Source = routeB, Target = gateway, IsDefault = true },
                new() { Source = gateway, Target = signalCatch },
                new() { Source = gateway, Target = messageCatch },
                new() { Source = signalCatch, Target = end },
                new() { Source = messageCatch, Target = end },
            ]);
        }
    }
}
