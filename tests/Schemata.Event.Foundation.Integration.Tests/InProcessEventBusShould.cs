using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;
using Xunit;

namespace Schemata.Event.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class InProcessEventBusShould
{
    [Fact]
    public async Task Dispatch_Unnamed_Derived_Event_Without_Reading_Json_Properties() {
        var received = new List<DerivedNotice>();
        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .UseProducer(p => p.UseInProcess());
        builder.Invoke(services);
        services.AddSingleton<IEventHandler<DerivedNotice>>(new CapturingDerivedHandler(received));

        await using var root  = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var bus    = scope.ServiceProvider.GetRequiredService<IEventBus>();
        var notice = new DerivedNotice();

        await bus.PublishAsync<IEvent>(notice);

        var actual = Assert.Single(received);
        Assert.Same(notice, actual);
    }

    [Fact]
    public async Task Static_Only_Scope_Does_Not_Resolve_Subscription_Source() {
        var received = new List<DerivedNotice>();
        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .UseProducer(p => p.UseInProcess())
               .UseConsumer(c => c.ConfigureScope("other-scope", _ => { }).MatchDynamic("flow"));
        builder.Invoke(services);
        services.AddSingleton<IEventHandler<DerivedNotice>>(new CapturingDerivedHandler(received));
        services.AddScoped<IEventSubscriptionSource>(_ => throw new InvalidOperationException("Subscription source must not be resolved."));

        await using var root  = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var bus    = scope.ServiceProvider.GetRequiredService<IEventBus>();
        var notice = new DerivedNotice();

        await bus.PublishAsync<IEvent>(notice);

        Assert.Same(notice, Assert.Single(received));
    }

    [Fact]
    public async Task Publish_Propagates_Lifecycle_Observer_Failure() {
        var throwing = new Mock<IEventLifecycleObserver>();
        throwing.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("observer boom"));
        var trailing = new Mock<IEventLifecycleObserver>();

        await using var services = CreateLocalServices(s => s
            .AddSingleton<IEventHandler<SampleEvent>>(Mock.Of<IEventHandler<SampleEvent>>())
            .AddSingleton(throwing.Object)
            .AddSingleton(trailing.Object));

        var bus = services.GetRequiredService<IEventBus>();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => bus.PublishAsync(new SampleEvent()));

        Assert.Equal("observer boom", failure.Message);
        trailing.Verify(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Consume_Advisor_Block_Skips_Handler_And_Throws() {
        var advisor = new Mock<IEventConsumeAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(AdviseResult.Block);

        var handler  = new Mock<IEventHandler<SampleEvent>>(MockBehavior.Strict);
        EventConsumption? observed = null;
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        observer.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                .Callback<EventContext, EventConsumption, CancellationToken>((_, result, _) => observed = result)
                .Returns(Task.CompletedTask);

        await using var services = CreateLocalServices(s => s
            .AddSingleton(advisor.Object)
            .AddSingleton(handler.Object)
            .AddSingleton(observer.Object));

        var bus = services.GetRequiredService<IEventBus>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => bus.PublishAsync(new SampleEvent()));

        Assert.Equal("Event consume blocked by advisor.", ex.Message);
        handler.VerifyNoOtherCalls();
        Assert.NotNull(observed);
        Assert.Equal(EventConsumptionStatus.Rejected, observed.Status);
        Assert.Equal(EventConsumptionScope.LocalName, observed.Group);
        Assert.Same(ex, observed.Error);
    }

    [Fact]
    public async Task Consume_Advisor_Handle_Skips_Handler_And_Completes() {
        var advisor = new Mock<IEventConsumeAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(AdviseResult.Handle);

        var handler = new Mock<IEventHandler<SampleEvent>>(MockBehavior.Strict);
        EventConsumption? observed = null;
        var observer = new Mock<IEventLifecycleObserver>();
        observer.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        observer.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                .Callback<EventContext, EventConsumption, CancellationToken>((_, result, _) => observed = result)
                .Returns(Task.CompletedTask);

        await using var services = CreateLocalServices(s => s
            .AddSingleton(advisor.Object)
            .AddSingleton(handler.Object)
            .AddSingleton(observer.Object));

        var bus = services.GetRequiredService<IEventBus>();

        await bus.PublishAsync(new SampleEvent());

        handler.VerifyNoOtherCalls();
        Assert.NotNull(observed);
        Assert.Equal(EventConsumptionStatus.Handled, observed.Status);
        Assert.Null(observed.Error);
    }

    [Fact]
    public async Task Sync_Handler_Async_Handler_And_Observer_Failures_Aggregate_Preserving_Original_Instances() {
        var syncFailure      = new InvalidOperationException("sync handler boom");
        var asyncFailure     = new ArgumentException("async handler boom");
        var observerFailure1 = new ApplicationException("observer 1 boom");
        var observerFailure2 = new TimeoutException("observer 2 boom");

        var syncHandler = new Mock<IEventHandler<SampleEvent>>();
        syncHandler.Setup(h => h.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                   .Throws(syncFailure);

        var asyncHandler = new Mock<IEventHandler<SampleEvent>>();
        asyncHandler.Setup(h => h.HandleAsync(It.IsAny<SampleEvent>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                    .Returns(async () => {
                        await Task.Yield();
                        throw asyncFailure;
                    });

        EventConsumption? seenByObserver2 = null;
        EventConsumption? seenByObserver3 = null;

        var observer1 = new Mock<IEventLifecycleObserver>();
        observer1.SetupGet(o => o.Order).Returns(1);
        observer1.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        observer1.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                 .ThrowsAsync(observerFailure1);

        var observer2 = new Mock<IEventLifecycleObserver>();
        observer2.SetupGet(o => o.Order).Returns(2);
        observer2.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        observer2.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                 .Callback<EventContext, EventConsumption, CancellationToken>((_, result, _) => seenByObserver2 = result)
                 .ThrowsAsync(observerFailure2);

        var observer3 = new Mock<IEventLifecycleObserver>();
        observer3.SetupGet(o => o.Order).Returns(3);
        observer3.Setup(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        observer3.Setup(o => o.OnConsumedAsync(It.IsAny<EventContext>(), It.IsAny<EventConsumption>(), It.IsAny<CancellationToken>()))
                 .Callback<EventContext, EventConsumption, CancellationToken>((_, result, _) => seenByObserver3 = result)
                 .Returns(Task.CompletedTask);

        await using var services = CreateLocalServices(s => s
            .AddSingleton(syncHandler.Object)
            .AddSingleton(asyncHandler.Object)
            .AddSingleton(observer1.Object)
            .AddSingleton(observer2.Object)
            .AddSingleton(observer3.Object));

        var bus = services.GetRequiredService<IEventBus>();

        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => bus.PublishAsync(new SampleEvent()));

        Assert.Equal([syncFailure, asyncFailure, observerFailure1, observerFailure2], aggregate.Flatten().InnerExceptions);

        Assert.NotNull(seenByObserver2);
        Assert.Equal(EventConsumptionStatus.Failed, seenByObserver2.Status);
        var agg2 = Assert.IsType<AggregateException>(seenByObserver2.Error);
        Assert.Equal([syncFailure, asyncFailure, observerFailure1], agg2.Flatten().InnerExceptions);

        Assert.NotNull(seenByObserver3);
        Assert.Equal(EventConsumptionStatus.Failed, seenByObserver3.Status);
        var agg3 = Assert.IsType<AggregateException>(seenByObserver3.Error);
        Assert.Equal([syncFailure, asyncFailure, observerFailure1, observerFailure2], agg3.Flatten().InnerExceptions);
    }

    [Fact]
    public async Task Broadcast_Awaits_All_Handlers_And_Scope_Disposal_Before_Returning() {
        var handler1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeEntered  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDispose  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed        = false;

        await using var services = CreateLocalServices(s => {
            s.AddScoped(_ => new GatedDisposable(disposeEntered, releaseDispose.Task, () => disposed = true));
            s.AddScoped<IEventHandler<SampleEvent>>(sp => {
                _ = sp.GetRequiredService<GatedDisposable>();
                return new GatedHandler(handler1Entered, Task.CompletedTask);
            });
            s.AddScoped<IEventHandler<SampleEvent>>(_ => new GatedHandler(handler2Entered, releaseHandler2.Task));
        });

        await using var scope = services.CreateAsyncScope();
        var publish = scope.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new SampleEvent());

        await Task.WhenAll(handler1Entered.Task, handler2Entered.Task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(publish.IsCompleted);
        Assert.False(disposed);

        releaseHandler2.SetResult();
        await disposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(publish.IsCompleted);

        releaseDispose.SetResult();
        await publish.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(disposed);
    }

    private static ServiceProvider CreateLocalServices(Action<IServiceCollection> configure) {
        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .UseProducer(p => p.UseInProcess());
        builder.Invoke(services);
        configure(services);
        return services.BuildServiceProvider();
    }

    public sealed class SampleEvent : IEvent;

    public sealed class DerivedNotice : IEvent
    {
        public string ThrowingProperty => throw new InvalidOperationException("Payload serialization must not run for local static delivery.");
    }

    private sealed class CapturingDerivedHandler(List<DerivedNotice> received) : IEventHandler<DerivedNotice>
    {
        public Task HandleAsync(DerivedNotice @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            received.Add(@event);
            return Task.CompletedTask;
        }
    }

    private sealed class GatedHandler(TaskCompletionSource entered, Task release) : IEventHandler<SampleEvent>
    {
        public async Task HandleAsync(SampleEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            entered.TrySetResult();
            await release.WaitAsync(ct);
        }
    }

    private sealed class GatedDisposable(TaskCompletionSource entered, Task release, Action onDisposed) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() {
            entered.TrySetResult();
            await release;
            onDisposed();
        }
    }
}
