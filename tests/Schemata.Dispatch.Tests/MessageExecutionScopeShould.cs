using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Dispatch.Runtime;
using Xunit;

namespace Schemata.Dispatch.Tests;

[Trait("Layer", "Unit")]
public class MessageExecutionScopeShould
{
    [Fact]
    public async Task RunAsync_Creation_Failure_Does_Not_Invoke_Work() {
        var failure = new InvalidOperationException("create");
        var factory = new Mock<IMessageExecutionScopeFactory>();
        factory.Setup(value => value.CreateAsync(It.IsAny<MessageContext?>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromException<MessageExecutionScope>(failure));
        var runner = new MessageExecutionScopeRunner(factory.Object);
        var invoked = false;

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync<int>(null, (_, _) => {
            invoked = true;
            return ValueTask.FromResult(1);
        }).AsTask());

        Assert.Same(failure, actual);
        Assert.False(invoked);
    }

    [Fact]
    public async Task RunAsync_Restore_Failure_Disposes_Created_Scope_And_Rethrows_Single_Failure() {
        var events = new List<string>();
        var failure = new InvalidOperationException("restore");
        var propagator = new Mock<IMessageContextPropagator>();
        propagator.Setup(value => value.RestoreAsync(It.IsAny<IReadOnlyDictionary<string, string?>>(), It.IsAny<IServiceProvider>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("restore")).Returns(ValueTask.FromException(failure));
        var provider = new Mock<IServiceProvider>();
        provider.Setup(value => value.GetService(typeof(IEnumerable<IMessageContextPropagator>)))
                .Returns(new[] { propagator.Object });
        var scope = new Mock<IServiceScope>();
        scope.SetupGet(value => value.ServiceProvider).Returns(provider.Object);
        scope.As<IAsyncDisposable>().Setup(value => value.DisposeAsync()).Callback(() => events.Add("dispose")).Returns(ValueTask.CompletedTask);
        var factory = new Mock<IMessageExecutionScopeFactory>();
        factory.Setup(value => value.CreateAsync(It.IsAny<MessageContext?>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("create"))
            .Returns(ValueTask.FromResult(new MessageExecutionScope(new AsyncServiceScope(scope.Object))));
        var runner = new MessageExecutionScopeRunner(factory.Object);
        var invoked = false;

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync<int>(new(new Dictionary<string, string?>()), (_, _) => {
            invoked = true;
            return ValueTask.FromResult(1);
        }).AsTask());

        Assert.Same(failure, actual);
        Assert.False(invoked);
        Assert.Equal(["create", "restore", "dispose"], events);
    }

    [Fact]
    public async Task RunAsync_Aggregates_Work_Failure_Before_Cleanup_Failure() {
        var body = new InvalidOperationException("work");
        var cleanup = new ApplicationException("cleanup");
        var events = new List<string>();
        var scope = new Mock<IServiceScope>();
        scope.SetupGet(value => value.ServiceProvider).Returns(Mock.Of<IServiceProvider>());
        scope.As<IAsyncDisposable>().Setup(value => value.DisposeAsync()).Callback(() => events.Add("dispose")).Returns(ValueTask.FromException(cleanup));
        var factory = new Mock<IMessageExecutionScopeFactory>();
        factory.Setup(value => value.CreateAsync(It.IsAny<MessageContext?>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("create"))
            .Returns(ValueTask.FromResult(new MessageExecutionScope(new AsyncServiceScope(scope.Object))));
        var runner = new MessageExecutionScopeRunner(factory.Object);

        var actual = await Assert.ThrowsAsync<AggregateException>(() => runner.RunAsync<int>(null, (_, _) => {
            events.Add("work");
            return ValueTask.FromException<int>(body);
        }).AsTask());

        Assert.Equal(new Exception[] { body, cleanup }, actual.InnerExceptions);
        Assert.Equal(["create", "work", "dispose"], events);
    }
}
