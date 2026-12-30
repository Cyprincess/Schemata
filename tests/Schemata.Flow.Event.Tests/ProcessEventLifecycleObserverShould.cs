using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Event.Skeleton;
using Schemata.Flow.Event.Events;
using Schemata.Flow.Event.Runtime;
using Schemata.Flow.Skeleton.Entities;
using Xunit;

namespace Schemata.Flow.Event.Tests;

public sealed class ProcessEventLifecycleObserverShould
{
    [Fact]
    public async Task Propagate_A_Failed_Start_Publication_With_The_Exact_Process_Version() {
        var process = new SchemataProcess { CanonicalName = "processes/p1", DefinitionName = "approval", DefinitionVersion = "2" };
        using var cancellation = new CancellationTokenSource();
        var failure = new InvalidOperationException("Event publication failed.");
        var bus = new Mock<IEventBus>(MockBehavior.Strict);
        bus.Setup(value => value.PublishAsync(It.Is<ProcessStartedEvent>(started =>
                started.ProcessCanonicalName == "processes/p1" && started.DefinitionName == "approval" && started.DefinitionVersion == "2"),
            process, cancellation.Token)).ThrowsAsync(failure);
        var services = Mock.Of<IServiceProvider>(value => value.GetService(typeof(IEventBus)) == bus.Object);
        var observer = new ProcessEventLifecycleObserver(services);

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
            () => observer.OnStartedAsync(process, cancellation.Token)));
        bus.VerifyAll();
    }

    [Fact]
    public async Task Reject_Start_Publication_When_The_Event_Bus_Is_Missing() {
        var observer = new ProcessEventLifecycleObserver(Mock.Of<IServiceProvider>());
        var process = new SchemataProcess { CanonicalName = "processes/p1", DefinitionName = "approval", DefinitionVersion = "2" };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => observer.OnStartedAsync(process));

        Assert.Contains(typeof(IEventBus).FullName!, error.Message, StringComparison.Ordinal);
    }
}
