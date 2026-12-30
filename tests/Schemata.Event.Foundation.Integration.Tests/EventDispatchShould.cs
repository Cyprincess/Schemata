using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Event.Foundation.Builders;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;
using Xunit;

namespace Schemata.Event.Foundation.Integration.Tests;

/// <summary>Unified publish/consume dispatch semantics of <see cref="EventBus" /> and <see cref="EventConsumer" />.</summary>
public class EventDispatchShould
{
    private const string EventName = "sample-event";

    [Fact]
    public async Task Publish_Handler_Succeeds_Notifies_Published_And_Processed() {
        var published = new List<EventContext>();
        var consumed  = new List<EventConsumption>();
        var observer  = CreateRecordingObserver(published, consumed);

        var handler = new Mock<IEventHandler<SampleEvent>>();
        handler.Setup(h => h.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .Returns(Task.CompletedTask);

        await using var root = BuildProvider(s => s
            .AddSingleton(observer.Object)
            .AddSingleton(handler.Object));

        await PublishAsync(root, new SampleEvent());

        var pub = Assert.Single(published);
        Assert.False(string.IsNullOrWhiteSpace(pub.EventId));
        var outcome = Assert.Single(consumed);
        Assert.Equal(EventConsumptionStatus.Processed, outcome.Status);
        Assert.Equal(EventConsumptionScope.LocalName, outcome.Group);
        Assert.Null(outcome.Error);
        handler.Verify(h => h.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Publish_Handler_Throws_Rethrows_Original_Exception_And_Notifies_Failed() {
        var failure   = new InvalidOperationException("handler failed");
        var consumed  = new List<EventConsumption>();
        var observer  = CreateRecordingObserver([], consumed);

        var handler = new Mock<IEventHandler<SampleEvent>>();
        handler.Setup(h => h.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .ThrowsAsync(failure);

        await using var root = BuildProvider(s => s
            .AddSingleton(observer.Object)
            .AddSingleton(handler.Object));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PublishAsync(root, new SampleEvent()));

        Assert.Same(failure, ex);
        var outcome = Assert.Single(consumed);
        Assert.Equal(EventConsumptionStatus.Failed, outcome.Status);
        Assert.Same(failure, outcome.Error);
    }

    [Fact]
    public async Task Publish_Advisor_Blocks_Throws_No_Observer_No_Handler_Invocation() {
        var observer = new Mock<IEventLifecycleObserver>(MockBehavior.Strict);
        var handler  = new Mock<IEventHandler<SampleEvent>>(MockBehavior.Strict);
        var advisor  = new Mock<IEventPublishAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(AdviseResult.Block);

        await using var root = BuildProvider(s => s
            .AddSingleton(observer.Object)
            .AddSingleton(advisor.Object)
            .AddSingleton(handler.Object));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PublishAsync(root, new SampleEvent()));

        Assert.Equal("Event publish blocked by advisor.", ex.Message);
        observer.VerifyNoOtherCalls();
        handler.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Publish_Advisor_Handle_Skips_Observers_And_Delivery() {
        var observer = new Mock<IEventLifecycleObserver>(MockBehavior.Strict);
        var handler  = new Mock<IEventHandler<SampleEvent>>(MockBehavior.Strict);
        var advisor  = new Mock<IEventPublishAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(AdviseResult.Handle);

        await using var root = BuildProvider(s => s
            .AddSingleton(observer.Object)
            .AddSingleton(advisor.Object)
            .AddSingleton(handler.Object));

        await PublishAsync(root, new SampleEvent());

        observer.VerifyNoOtherCalls();
        handler.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Consume_Observers_Run_In_Stable_Ascending_Order_With_Tie_Breaking_By_Registration() {
        var calls = new List<string>();

        await using var root = BuildProvider(s => s
            .AddSingleton<IEventLifecycleObserver>(new OrderedObserver("max", SchemataConstants.Orders.Max, calls))
            .AddSingleton<IEventLifecycleObserver>(new OrderedObserver("late", 50, calls))
            .AddSingleton<IEventLifecycleObserver>(new DefaultOrderObserver("default-first", calls))
            .AddSingleton<IEventLifecycleObserver>(new DefaultOrderObserver("default-second", calls))
            .AddSingleton<IEventLifecycleObserver>(new OrderedObserver("early", -10, calls))
            .AddSingleton(Mock.Of<IEventHandler<SampleEvent>>()));

        await PublishAsync(root, new SampleEvent());

        Assert.Equal(["early", "default-first", "default-second", "late", "max"], calls);
    }

    [Fact]
    public async Task Publish_Without_Any_Handler_Finalizes_As_Ignored_And_Notifies_Observers() {
        var published = new List<EventContext>();
        var consumed  = new List<EventConsumption>();
        var observer  = CreateRecordingObserver(published, consumed);

        await using var root = BuildProvider(s => s.AddSingleton(observer.Object));

        await PublishAsync(root, new SampleEvent());

        Assert.Single(published);
        var outcome = Assert.Single(consumed);
        Assert.Equal(EventConsumptionStatus.Ignored, outcome.Status);
        Assert.Null(outcome.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Typed_Handlers_Precede_General_Handlers_In_Registration_Order(bool typedFirst) {
        var order    = new List<string>();
        var typed1   = new RecordingTypedHandler("typed-1", order);
        var typed2   = new RecordingTypedHandler("typed-2", order);
        var general1 = new RecordingGeneralHandler("general-1", order);
        var general2 = new RecordingGeneralHandler("general-2", order);

        await using var root = BuildProvider(s => {
            if (typedFirst) {
                s.AddSingleton<IEventHandler<SampleEvent>>(typed1)
                 .AddSingleton<IEventHandler<SampleEvent>>(typed2)
                 .AddSingleton<IEventHandler<IEvent>>(general1)
                 .AddSingleton<IEventHandler<IEvent>>(general2);
            } else {
                s.AddSingleton<IEventHandler<IEvent>>(general1)
                 .AddSingleton<IEventHandler<IEvent>>(general2)
                 .AddSingleton<IEventHandler<SampleEvent>>(typed1)
                 .AddSingleton<IEventHandler<SampleEvent>>(typed2);
            }
        });

        await PublishAsync(root, new SampleEvent());

        Assert.Equal(["typed-1", "typed-2", "general-1", "general-2"], order);
    }

    [Fact]
    public async Task Deduplicates_Same_Instance_Registered_Twice_And_Keeps_Distinct_Instances() {
        var shared  = new RecordingDualHandler();
        var other1  = new RecordingDualHandler();
        var other2  = new RecordingDualHandler();

        await using var root = BuildProvider(s => s
            .AddSingleton<IEventHandler<SampleEvent>>(shared)
            .AddSingleton<IEventHandler<IEvent>>(shared)
            .AddSingleton<IEventHandler<SampleEvent>>(other1)
            .AddSingleton<IEventHandler<IEvent>>(other2));

        await PublishAsync(root, new SampleEvent());

        Assert.Equal(1, shared.Calls);
        Assert.Equal(1, other1.Calls);
        Assert.Equal(1, other2.Calls);
    }

    [Fact]
    public async Task Resolves_Each_Transient_Handler_Candidate_Once_Per_Delivery() {
        var constructed = 0;
        var invoked     = 0;

        await using var root = BuildProvider(s => s
            .AddTransient<IEventHandler<SampleEvent>>(_ => {
                constructed++;
                return new CallbackTypedHandler(() => invoked++);
            }));

        await PublishAsync(root, new SampleEvent());

        Assert.Equal(1, constructed);
        Assert.Equal(1, invoked);
    }

    [Fact]
    public async Task Value_Type_Event_Invokes_Both_Typed_And_General_Handlers() {
        var typedCalls   = 0;
        var generalCalls = 0;
        var payload      = new ValueEvent(42);

        await using var root = BuildProvider(s => s
            .AddSingleton<IEventHandler<ValueEvent>>(new CallbackValueHandler(v => {
                Assert.Equal(42, v.Number);
                typedCalls++;
            }))
            .AddSingleton<IEventHandler<IEvent>>(new CallbackGeneralHandler(ev => {
                Assert.Equal(payload, ev);
                generalCalls++;
            })));

        await PublishAsync(root, payload);

        Assert.Equal(1, typedCalls);
        Assert.Equal(1, generalCalls);
    }

    [Fact]
    public async Task CompetingConsumers_Invokes_Only_First_Eligible_Candidate() {
        var order   = new List<string>();
        var dynamic = new RecordingDynamicHandler("other-kind", "dynamic", order);
        var typed1  = new RecordingTypedHandler("typed-1", order);
        var typed2  = new RecordingTypedHandler("typed-2", order);
        var general = new RecordingGeneralHandler("general", order);

        await using var root = BuildProvider(
            s => s
                .AddSingleton<IEventHandler<IEvent>>(dynamic)
                .AddSingleton<IEventHandler<SampleEvent>>(typed1)
                .AddSingleton<IEventHandler<SampleEvent>>(typed2)
                .AddSingleton<IEventHandler<IEvent>>(general),
            configureEvent: eb => eb.ConfigureRouting<SampleEvent>(EventRouting.CompetingConsumers));

        await PublishAsync(root, new SampleEvent());

        Assert.Equal(["typed-1"], order);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Reject_A_Named_Context_Whose_Event_Does_Not_Match_The_Registered_Type() {
        var consumed = new List<EventConsumption>();
        var advisor = new Mock<IEventConsumeAdvisor>(MockBehavior.Strict);
        var handler = new Mock<IEventHandler<IEvent>>(MockBehavior.Strict);
        await using var root = BuildProvider(s => s.AddSingleton(advisor.Object).AddSingleton(handler.Object)
                .AddSingleton(CreateRecordingObserver([], consumed).Object)
                .AddScoped<IEventSubscriptionSource>(_ => throw new InvalidOperationException("Rejected events must not match.")),
            configureEvent: builder => builder.RegisterEvent<SampleEvent>(EventName));
        await using var scope = root.CreateAsyncScope();
        var consumer = scope.ServiceProvider.GetRequiredService<EventConsumer>();
        var group = new EventConsumptionScope("test", new HashSet<string>(StringComparer.Ordinal) { "dynamic" });
        var context = new EventContext(new ValueEvent(1), EventName, "evt-wrong-type", null, null,
            static () => ReadOnlyMemory<byte>.Empty);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => consumer.ConsumeAsync(context, group, scope.ServiceProvider));
        var result = Assert.Single(consumed);
        Assert.Equal(EventConsumptionStatus.Rejected, result.Status);
        Assert.Same(error, result.Error);
        advisor.VerifyNoOtherCalls();
        handler.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Consume_Advisor_Sees_Current_Match_Projection_And_Missing_Dynamic_Handler_Fails() {
        var match  = new EventSubscriptionMatch("sub-1", "custom", EventName, "targets/1", null, "step-1");
        var source = new Mock<IEventSubscriptionSource>(MockBehavior.Strict);
        source.Setup(s => s.MatchAsync(
                  It.Is<EventConsumptionScope>(scope => scope.SubscriptionKinds.Contains("custom")),
                  EventName,
                  It.IsAny<IReadOnlyDictionary<string, string>>(),
                  It.IsAny<CancellationToken>()))
              .Returns(ValueTask.FromResult<IReadOnlyList<EventSubscriptionMatch>>([match]));

        IReadOnlyList<EventSubscriptionMatch>? seenInAdvisor = null;
        var advisor = new Mock<IEventConsumeAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<CancellationToken>()))
               .Returns((AdviceContext _, EventContext _, IReadOnlyList<EventSubscriptionMatch> matches, CancellationToken _) => {
                   seenInAdvisor = matches;
                   return Task.FromResult(AdviseResult.Continue);
               });

        var consumed = new List<EventConsumption>();
        var observer = CreateRecordingObserver([], consumed);

        await using var root = BuildProvider(
            s => s
                .AddSingleton(source.Object)
                .AddSingleton(advisor.Object)
                .AddSingleton(observer.Object),
            configureEvent: eb => eb
                .RegisterEvent<SampleEvent>(EventName)
                .UseConsumer(c => c.UseInProcess().MatchDynamic("custom")));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => PublishAsync(root, new SampleEvent()));

        Assert.Contains("custom", error.Message);
        Assert.Equal([match], seenInAdvisor);
        var outcome = Assert.Single(consumed);
        Assert.Equal(EventConsumptionStatus.Failed, outcome.Status);
        Assert.Same(error, outcome.Error);
    }

    private static ServiceProvider BuildProvider(
        Action<IServiceCollection> configureServices,
        Action<EventBuilder>?      configureEvent = null
    ) {
        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        var events   = builder.UseEvent().UseProducer(p => p.UseInProcess());
        configureEvent?.Invoke(events);
        builder.Invoke(services);
        configureServices(services);
        return services.BuildServiceProvider();
    }

    private static async Task PublishAsync<TEvent>(ServiceProvider root, TEvent @event)
        where TEvent : IEvent {
        await using var scope = root.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(@event);
    }

    private static Mock<IEventLifecycleObserver> CreateRecordingObserver(
        List<EventContext>     published,
        List<EventConsumption> consumed
    ) {
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .Callback<EventContext, CancellationToken>((ctx, _) => published.Add(ctx))
                .Returns(Task.CompletedTask);
        observer.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                .Callback<EventContext, EventConsumption, CancellationToken>((_, result, _) => consumed.Add(result))
                .Returns(Task.CompletedTask);
        return observer;
    }

    public sealed class SampleEvent : IEvent;
    public readonly record struct ValueEvent(int Number) : IEvent;

    private sealed class RecordingTypedHandler(string label, List<string> order) : IEventHandler<SampleEvent>
    {
        public Task HandleAsync(SampleEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            order.Add(label);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingGeneralHandler(string label, List<string> order) : IEventHandler<IEvent>
    {
        public Task HandleAsync(IEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            order.Add(label);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingDynamicHandler(string kind, string label, List<string> order)
        : IEventHandler<IEvent>, IDynamicEventHandler
    {
        public string SubscriptionKind => kind;

        public Task HandleAsync(IEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            order.Add(label);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingDualHandler : IEventHandler<SampleEvent>, IEventHandler<IEvent>
    {
        public int Calls;

        public Task HandleAsync(SampleEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            Calls++;
            return Task.CompletedTask;
        }

        public Task HandleAsync(IEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class CallbackTypedHandler(Action onHandle) : IEventHandler<SampleEvent>
    {
        public Task HandleAsync(SampleEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            onHandle();
            return Task.CompletedTask;
        }
    }

    private sealed class CallbackValueHandler(Action<ValueEvent> onHandle) : IEventHandler<ValueEvent>
    {
        public Task HandleAsync(ValueEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            onHandle(@event);
            return Task.CompletedTask;
        }
    }

    private sealed class CallbackGeneralHandler(Action<IEvent> onHandle) : IEventHandler<IEvent>
    {
        public Task HandleAsync(IEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            onHandle(@event);
            return Task.CompletedTask;
        }
    }

    private sealed class OrderedObserver(string label, int order, List<string> calls) : IEventLifecycleObserver
    {
        public int Order => order;

        public Task OnPublishedAsync(EventContext context, CancellationToken ct = default) => Task.CompletedTask;

        public Task OnConsumedAsync(EventContext context, EventConsumption result, CancellationToken ct = default) {
            calls.Add(label);
            return Task.CompletedTask;
        }
    }

    private sealed class DefaultOrderObserver(string label, List<string> calls) : IEventLifecycleObserver
    {
        public Task OnPublishedAsync(EventContext context, CancellationToken ct = default) => Task.CompletedTask;

        public Task OnConsumedAsync(EventContext context, EventConsumption result, CancellationToken ct = default) {
            calls.Add(label);
            return Task.CompletedTask;
        }
    }
}
