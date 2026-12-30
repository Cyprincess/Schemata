using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Schemata.Dispatch.Tests;

[Trait("Layer", "Unit")]
public sealed class MessageContextsShould
{
    [Fact]
    public async Task CaptureAsync_WhenRunnerResolutionThrows_DisposesBootstrapAndAggregatesFailures() {
        var resolution = new InvalidOperationException("runner resolution failed");
        var disposal = new InvalidOperationException("bootstrap disposal failed");
        var bootstrap = new Mock<IServiceProvider>();
        bootstrap.Setup(value => value.GetService(typeof(IEnumerable<IMessageContextPropagator>)))
                 .Returns(Array.Empty<IMessageContextPropagator>());
        bootstrap.Setup(value => value.GetService(typeof(IMessageExecutionScopeRunner))).Throws(resolution);
        var scope = new Mock<IServiceScope>();
        scope.SetupGet(value => value.ServiceProvider).Returns(bootstrap.Object);
        var asyncScope = scope.As<IAsyncDisposable>();
        asyncScope.Setup(value => value.DisposeAsync()).Returns(() => ValueTask.FromException(disposal));
        var factory = new Mock<IServiceScopeFactory>();
        factory.Setup(value => value.CreateScope()).Returns(scope.Object);
        var root = new Mock<IServiceProvider>();
        root.Setup(value => value.GetService(typeof(IServiceScopeFactory))).Returns(factory.Object);

        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => MessageContexts.CaptureAsync(root.Object).AsTask());

        Assert.Collection(aggregate.InnerExceptions,
            failure => Assert.Same(resolution, failure), failure => Assert.Same(disposal, failure));
        asyncScope.Verify(value => value.DisposeAsync(), Times.Once);
    }
}
