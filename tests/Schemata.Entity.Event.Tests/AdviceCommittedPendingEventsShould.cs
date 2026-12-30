using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Event.Advisors;
using Schemata.Entity.Event.Tests.Fixtures;
using Schemata.Event.Skeleton;
using Xunit;

namespace Schemata.Entity.Event.Tests;

public class AdviceCommittedPendingEventsShould
{
    [Fact]
    public async Task Await_The_Buffered_Event_Publication_And_Propagate_Its_Cancellation() {
        var bus = new Mock<IEventBus>(MockBehavior.Strict);
        using var cancellation = new CancellationTokenSource();
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bus.Setup(b => b.PublishAsync<IEvent>(new WidgetRenamed("hub"), cancellation.Token)).Returns(publish.Task);
        var entity = new Widget();
        entity.Rename("hub");

        var callback = Prepare(bus, entity);
        Assert.NotNull(callback);
        var completion = callback(cancellation.Token);
        Assert.False(completion.IsCompleted);

        publish.SetCanceled(cancellation.Token);
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => completion);
        Assert.Equal(cancellation.Token, canceled.CancellationToken);
        Assert.Single(bus.Invocations);
    }

    [Fact]
    public async Task Publish_EveryEventTheEntityRaised_NotJustTheFirst() {
        var bus    = new Mock<IEventBus>();
        var entity = new Widget();
        entity.Rename("first");
        entity.Rename("second");
        entity.Rename("third");

        var callback = Prepare(bus, entity);
        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        Assert.Collection(bus.Invocations,
            call => Assert.Equal(new WidgetRenamed("first"), call.Arguments[0]),
            call => Assert.Equal(new WidgetRenamed("second"), call.Arguments[0]),
            call => Assert.Equal(new WidgetRenamed("third"), call.Arguments[0]));
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public void Publish_Nothing_AtPrepareTime() {
        // Prepare is side-effect free: events leave the entity only when the post-commit
        // callback runs, so a rolled-back transaction never publishes.
        var bus    = new Mock<IEventBus>();
        var entity = new Widget();
        entity.Rename("hub");

        var callback = Prepare(bus, entity);

        Assert.NotNull(callback);
        bus.Verify(b => b.PublishAsync(It.IsAny<IEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public void Prepare_Nothing_ForAnEntityThatDoesNotBufferEvents() {
        var bus     = new Mock<IEventBus>();
        var advisor = new AdviceCommittedPendingEvents<Plain>(bus.Object);

        var callback = advisor.Prepare(new(), Operations.Create);

        Assert.Null(callback);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Publish_Nothing_WhenTheEntityBufferedNoEvents() {
        var bus    = new Mock<IEventBus>();
        var entity = new Widget();

        var callback = Prepare(bus, entity);
        Assert.NotNull(callback);
        await callback(CancellationToken.None);

        bus.Verify(b => b.PublishAsync(It.IsAny<IEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Drain_TheEntity_SoASecondCallbackRepublishesNothing() {
        // Two mutations capturing the same entity: only the first callback to run observes the
        // buffered events, because draining dequeues them.
        var bus    = new Mock<IEventBus>();
        var entity = new Widget();
        entity.Rename("hub");

        var first = Prepare(bus, entity);
        var second = Prepare(bus, entity);
        Assert.NotNull(first);
        Assert.NotNull(second);
        await first(CancellationToken.None);
        await second(CancellationToken.None);

        bus.Verify(b => b.PublishAsync(It.IsAny<IEvent>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task Stop_Publishing_On_Failure_Without_Retrying_Or_Leaving_Events_Buffered() {
        var failure = new InvalidOperationException("publish failed");
        var bus     = new Mock<IEventBus>();
        bus.Setup(b => b.PublishAsync(It.IsAny<IEvent>(), It.IsAny<CancellationToken>()))
           .ThrowsAsync(failure);
        var entity = new Widget();
        entity.Rename("first");
        entity.Rename("second");

        var callback = Prepare(bus, entity);
        Assert.NotNull(callback);

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => callback(CancellationToken.None)));
        bus.Verify(b => b.PublishAsync(It.IsAny<IEvent>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(entity.DequeuePendingEvents());
    }

    private static Func<CancellationToken, Task>? Prepare(Mock<IEventBus> bus, Widget entity) {
        var advisor = new AdviceCommittedPendingEvents<Widget>(bus.Object);

        return advisor.Prepare(entity, Operations.Create);
    }
}
