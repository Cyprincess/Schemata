using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using RabbitMQ.Client;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Event.Foundation.Builders;
using Schemata.Event.RabbitMq;
using Schemata.Event.RabbitMq.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Event.RabbitMq.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class EventTransportParityShould
{
    private const string EventName = "parity/notice";
    private const string Kind      = "flow";

    public static IEnumerable<object[]> Scenarios() => [
        [ParityScenario.StaticOnly],
        [ParityScenario.DynamicOnly],
        [ParityScenario.StaticAndDynamic],
        [ParityScenario.NoInterest],
        [ParityScenario.CorrelationMismatch],
        [ParityScenario.DuplicateRegistration],
        [ParityScenario.Broadcast],
        [ParityScenario.CompetingConsumers],
        [ParityScenario.AdvisorHandle],
        [ParityScenario.AdvisorBlock],
        [ParityScenario.HandlerFailure],
        [ParityScenario.ObserverFailure],
        [ParityScenario.DisposalFailure],
    ];

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task Local_And_RabbitMq_Produce_Identical_Consumption_Outcomes_And_Settlement(ParityScenario scenario) {
        var local  = await RunLocalAsync(scenario);
        var broker = await RunRabbitMqAsync(scenario);

        Assert.Equal(local.AdvisorInvocations, broker.AdvisorInvocations);
        Assert.Equal(local.HandlerCalls, broker.HandlerCalls);
        Assert.Equal(local.ObservedStatuses, broker.ObservedStatuses);
        Assert.Equal(local.Disposals, broker.Disposals);
        Assert.Equal(local.Failed, broker.Failed);

        var expectAck = scenario is not (ParityScenario.AdvisorBlock
                                      or ParityScenario.HandlerFailure
                                      or ParityScenario.ObserverFailure
                                      or ParityScenario.DisposalFailure);
        Assert.Equal(expectAck ? 1 : 0, broker.Acks);
        Assert.Equal(expectAck ? 0 : 1, broker.Nacks);
    }

    private static async Task<RunTrace> RunLocalAsync(ParityScenario scenario) {
        var trace    = new RunTrace();
        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        var events   = builder.UseEvent()
                              .RegisterEvent<ParityEvent>(EventName)
                              .UseProducer(p => p.UseInProcess())
                              .UseConsumer(c => {
                                  c.UseInProcess();
                                  if (UsesDynamic(scenario)) {
                                      c.MatchDynamic(Kind);
                                  }
                              });
        ConfigureScenario(events, services, scenario, trace);
        builder.Invoke(services);

        await using var root  = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var             bus   = scope.ServiceProvider.GetRequiredService<IEventBus>();
        var             corr  = CorrelationFor(scenario);

        try {
            await bus.PublishAsync(new ParityEvent("p-1"), corr);
        } catch {
            trace.Failed = true;
        }

        return trace;
    }

    private static async Task<RunTrace> RunRabbitMqAsync(ParityScenario scenario) {
        var trace = new RunTrace();

        // Producer host publishes into a mocked channel capturing the wire message.
        BasicProperties? wireProps = null;
        byte[]?          wireBody  = null;
        string?          wireKey   = null;
        var producerChannel = new Mock<IChannel>();
        producerChannel.Setup(c => c.ExchangeDeclareAsync(
                           It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                           It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                       .Returns(Task.CompletedTask);
        producerChannel.Setup(c => c.BasicPublishAsync(
                           It.IsAny<string>(), It.IsAny<string>(), true, It.IsAny<BasicProperties>(),
                           It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                       .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                           (_, key, _, props, body, _) => {
                               wireKey   = key;
                               wireProps = props;
                               wireBody  = body.ToArray();
                           })
                       .Returns(ValueTask.CompletedTask);
        producerChannel.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var producerConn = new Mock<IConnection>();
        producerConn.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(producerChannel.Object);
        var producerConns = new Mock<IRabbitMqConnectionProvider>();
        producerConns.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>()))
                     .Returns(new ValueTask<IConnection>(producerConn.Object));

        var producerServices = new ServiceCollection();
        var producerBuilder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        producerBuilder.UseEvent()
                       .RegisterEvent<ParityEvent>(EventName)
                       .UseProducer(p => p.UseRabbitMq());
        producerBuilder.Invoke(producerServices);
        producerServices.AddSingleton(producerConns.Object);

        await using (var producerRoot = producerServices.BuildServiceProvider())
        await using (var scope = producerRoot.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<IEventBus>()
                       .PublishAsync(new ParityEvent("p-1"), CorrelationFor(scenario));
        }

        Assert.NotNull(wireKey);
        Assert.NotNull(wireProps);
        Assert.NotNull(wireBody);

        // Consumer host receives the captured wire message through real IAsyncBasicConsumer.HandleBasicDeliverAsync.
        var ready           = new TaskCompletionSource<IAsyncBasicConsumer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumerChannel = RabbitMqConsumerHostShould.CreateChannelMock(ready);
        consumerChannel.Setup(c => c.BasicAckAsync(It.IsAny<ulong>(), false, It.IsAny<CancellationToken>()))
                       .Callback(() => trace.Acks++)
                       .Returns(ValueTask.CompletedTask);
        consumerChannel.Setup(c => c.BasicNackAsync(It.IsAny<ulong>(), false, false, It.IsAny<CancellationToken>()))
                       .Callback(() => trace.Nacks++)
                       .Returns(ValueTask.CompletedTask);
        var consumerConn = new Mock<IConnection>();
        consumerConn.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(consumerChannel.Object);
        var consumerConns = new Mock<IRabbitMqConnectionProvider>();
        consumerConns.Setup(c => c.GetConnectionAsync(It.IsAny<CancellationToken>()))
                     .Returns(new ValueTask<IConnection>(consumerConn.Object));

        var consumerServices = new ServiceCollection();
        var consumerBuilder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        var events           = consumerBuilder.UseEvent()
                                              .RegisterEvent<ParityEvent>(EventName)
                                              .UseConsumer(c => {
                                                  c.UseRabbitMq(o => {
                                                      o.QueueName = "parity.worker";
                                                      o.EventNames.Add(EventName);
                                                  });
                                                  if (UsesDynamic(scenario)) {
                                                      c.MatchDynamic(Kind);
                                                  }
                                              });
        ConfigureScenario(events, consumerServices, scenario, trace);
        consumerBuilder.Invoke(consumerServices);
        consumerServices.AddSingleton(consumerConns.Object);

        await using var consumerRoot = consumerServices.BuildServiceProvider();
        var             host         = consumerRoot.GetServices<IHostedService>().OfType<RabbitMqConsumerHost>().Single();
        await host.StartAsync(CancellationToken.None);
        var consumer = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await consumer.HandleBasicDeliverAsync("c", 1, false, "schemata.events", wireKey, wireProps, wireBody, CancellationToken.None);
        await host.StopAsync(CancellationToken.None);

        trace.Failed = trace.Nacks > 0;
        return trace;
    }

    private static bool UsesDynamic(ParityScenario scenario) => scenario is ParityScenario.DynamicOnly
                                                                         or ParityScenario.StaticAndDynamic
                                                                         or ParityScenario.CorrelationMismatch;

    private static IReadOnlyDictionary<string, string> CorrelationFor(ParityScenario scenario) =>
        scenario == ParityScenario.CorrelationMismatch
            ? new Dictionary<string, string>(StringComparer.Ordinal) { ["order"] = "wrong" }
            : new Dictionary<string, string>(StringComparer.Ordinal) { ["order"] = "o-1" };

    private static void ConfigureScenario(
        EventBuilder       events,
        IServiceCollection services,
        ParityScenario     scenario,
        RunTrace           trace
    ) {
        if (scenario == ParityScenario.CompetingConsumers) {
            events.ConfigureRouting<ParityEvent>(EventRouting.CompetingConsumers);
        }

        services.AddScoped(_ => new ScopedCleanup(trace, failOnDispose: scenario == ParityScenario.DisposalFailure));

        var advisor = new Mock<IEventConsumeAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<CancellationToken>()))
               .Returns((AdviceContext advice, EventContext _, IReadOnlyList<EventSubscriptionMatch> _, CancellationToken _) => {
                   advice.ServiceProvider.GetRequiredService<ScopedCleanup>();
                   trace.AdvisorInvocations++;
                   return Task.FromResult(scenario switch {
                       ParityScenario.AdvisorHandle => AdviseResult.Handle,
                       ParityScenario.AdvisorBlock  => AdviseResult.Block,
                       _                            => AdviseResult.Continue,
                   });
               });
        services.AddSingleton(advisor.Object);

        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        observer.Setup(o => o.OnDeliveredAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        observer.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                .Returns((EventContext _, EventConsumption result, CancellationToken _) => {
                    trace.ObservedStatuses.Add(result.Status);
                    if (scenario == ParityScenario.ObserverFailure) {
                        return Task.FromException(new InvalidOperationException("observer failed"));
                    }

                    return Task.CompletedTask;
                });
        services.AddSingleton(observer.Object);

        if (UsesDynamic(scenario)) {
            var source = new Mock<IEventSubscriptionSource>();
            source.Setup(s => s.MatchAsync(It.IsAny<EventConsumptionScope>(), EventName, It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
                  .Returns((EventConsumptionScope _, string ev, IReadOnlyDictionary<string, string> corr, CancellationToken _) => {
                      if (corr.TryGetValue("order", out var order) && order == "o-1") {
                          return ValueTask.FromResult<IReadOnlyList<EventSubscriptionMatch>>([
                              new EventSubscriptionMatch("sub-1", Kind, ev, "target/1", null, "step-1"),
                          ]);
                      }

                      return ValueTask.FromResult<IReadOnlyList<EventSubscriptionMatch>>(Array.Empty<EventSubscriptionMatch>());
                  });
            services.AddSingleton(source.Object);
            services.AddSingleton<IEventHandler<IEvent>>(new DynamicHandler(trace));
        }

        switch (scenario) {
            case ParityScenario.StaticOnly:
            case ParityScenario.StaticAndDynamic:
            case ParityScenario.AdvisorHandle:
            case ParityScenario.AdvisorBlock:
            case ParityScenario.ObserverFailure:
            case ParityScenario.DisposalFailure:
                services.AddSingleton<IEventHandler<ParityEvent>>(new NamedTypedHandler("static-1", trace, false));
                break;

            case ParityScenario.DuplicateRegistration:
                var shared = new NamedTypedHandler("dup", trace, false);
                services.AddSingleton<IEventHandler<ParityEvent>>(shared);
                services.AddSingleton<IEventHandler<ParityEvent>>(shared);
                break;

            case ParityScenario.Broadcast:
            case ParityScenario.CompetingConsumers:
                services.AddSingleton<IEventHandler<ParityEvent>>(new NamedTypedHandler("typed-1", trace, false));
                services.AddSingleton<IEventHandler<ParityEvent>>(new NamedTypedHandler("typed-2", trace, false));
                services.AddSingleton<IEventHandler<IEvent>>(new NamedGeneralHandler("general-1", trace));
                break;

            case ParityScenario.HandlerFailure:
                services.AddSingleton<IEventHandler<ParityEvent>>(new NamedTypedHandler("failing", trace, true));
                break;

            case ParityScenario.DynamicOnly:
            case ParityScenario.NoInterest:
            case ParityScenario.CorrelationMismatch:
                break;
        }
    }

    public enum ParityScenario
    {
        StaticOnly,
        DynamicOnly,
        StaticAndDynamic,
        NoInterest,
        CorrelationMismatch,
        DuplicateRegistration,
        Broadcast,
        CompetingConsumers,
        AdvisorHandle,
        AdvisorBlock,
        HandlerFailure,
        ObserverFailure,
        DisposalFailure,
    }

    public sealed record ParityEvent(string Id) : IEvent;

    private sealed class RunTrace
    {
        public int                          AdvisorInvocations { get; set; }
        public List<string>                 HandlerCalls       { get; } = [];
        public List<EventConsumptionStatus> ObservedStatuses   { get; } = [];
        public int                          Disposals          { get; set; }
        public bool                         Failed             { get; set; }
        public int                          Acks               { get; set; }
        public int                          Nacks              { get; set; }
    }

    private sealed class NamedTypedHandler(string label, RunTrace trace, bool fail) : IEventHandler<ParityEvent>
    {
        public Task HandleAsync(ParityEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            trace.HandlerCalls.Add(label);
            if (fail) {
                return Task.FromException(new InvalidOperationException("handler failed"));
            }

            return Task.CompletedTask;
        }
    }

    private sealed class NamedGeneralHandler(string label, RunTrace trace) : IEventHandler<IEvent>
    {
        public Task HandleAsync(IEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            trace.HandlerCalls.Add(label);
            return Task.CompletedTask;
        }
    }

    private sealed class DynamicHandler(RunTrace trace) : IEventHandler<IEvent>, IDynamicEventHandler
    {
        public string SubscriptionKind => Kind;

        public Task HandleAsync(IEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            trace.HandlerCalls.Add("dynamic");
            return Task.CompletedTask;
        }
    }

    private sealed class ScopedCleanup(RunTrace trace, bool failOnDispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() {
            trace.Disposals++;
            if (failOnDispose) {
                return ValueTask.FromException(new InvalidOperationException("scope cleanup failed"));
            }

            return ValueTask.CompletedTask;
        }
    }
}
