using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Moq;
using RabbitMQ.Client;
using Schemata.Transport.RabbitMq.Runtime;
using Xunit;

namespace Schemata.Transport.RabbitMq.Tests;

public class RabbitMqConnectionProviderShould
{
    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Disposed_Provider_Rejects_Connection_Acquisition_Without_Connecting() {
        var factory = new Mock<IConnectionFactory>(MockBehavior.Strict);
        var provider = new RabbitMqConnectionProvider(Options.Create(new RabbitMqConnectionOptions()), factory.Object);
        await provider.DisposeAsync();
        await provider.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await provider.GetConnectionAsync());
        factory.VerifyNoOtherCalls();
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Open_Connection_Is_Cached_Across_Sequential_Calls() {
        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var factory = new Mock<IConnectionFactory>();
        factory.Setup(f => f.CreateConnectionAsync(It.IsAny<CancellationToken>()))
               .ReturnsAsync(connection.Object);

        await using var provider = new RabbitMqConnectionProvider(Options.Create(new RabbitMqConnectionOptions()), factory.Object);

        var first  = await provider.GetConnectionAsync();
        var second = await provider.GetConnectionAsync();

        Assert.Same(connection.Object, first);
        Assert.Same(first, second);
        factory.Verify(f => f.CreateConnectionAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Closed_Connection_Is_Disposed_And_Recreated() {
        var isOpen = true;
        var stale  = new Mock<IConnection>();
        stale.SetupGet(c => c.IsOpen).Returns(() => isOpen);
        stale.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var fresh = new Mock<IConnection>();
        fresh.SetupGet(c => c.IsOpen).Returns(true);
        fresh.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var factory = new Mock<IConnectionFactory>();
        factory.SetupSequence(f => f.CreateConnectionAsync(It.IsAny<CancellationToken>()))
               .ReturnsAsync(stale.Object)
               .ReturnsAsync(fresh.Object);

        await using var provider = new RabbitMqConnectionProvider(Options.Create(new RabbitMqConnectionOptions()), factory.Object);

        var first = await provider.GetConnectionAsync();
        Assert.Same(stale.Object, first);

        isOpen = false;
        var second = await provider.GetConnectionAsync();

        Assert.Same(fresh.Object, second);
        stale.Verify(c => c.DisposeAsync(), Times.Once);
        factory.Verify(f => f.CreateConnectionAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Concurrent_Callers_On_Closed_Connection_Create_Only_One_Fresh_Connection() {
        var stale = new Mock<IConnection>();
        stale.SetupGet(c => c.IsOpen).Returns(false);
        stale.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var fresh = new Mock<IConnection>();
        fresh.SetupGet(c => c.IsOpen).Returns(true);
        fresh.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var gate    = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls   = 0;
        var factory = new Mock<IConnectionFactory>();
        factory.Setup(f => f.CreateConnectionAsync(It.IsAny<CancellationToken>()))
               .Returns(() => {
                   var attempt = Interlocked.Increment(ref calls);
                   return attempt == 1 ? Task.FromResult(stale.Object) : gate.Task;
               });

        await using var provider = new RabbitMqConnectionProvider(Options.Create(new RabbitMqConnectionOptions()), factory.Object);

        Assert.Same(stale.Object, await provider.GetConnectionAsync());

        var t1 = provider.GetConnectionAsync().AsTask();
        var t2 = provider.GetConnectionAsync().AsTask();
        gate.SetResult(fresh.Object);

        var results = await Task.WhenAll(t1, t2);
        Assert.Same(fresh.Object, results[0]);
        Assert.Same(fresh.Object, results[1]);
        stale.Verify(c => c.DisposeAsync(), Times.Once);
        factory.Verify(f => f.CreateConnectionAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }
}
