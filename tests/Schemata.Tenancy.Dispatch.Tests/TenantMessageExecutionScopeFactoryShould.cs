using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Dispatch;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Xunit;

namespace Schemata.Tenancy.Dispatch.Tests;

public sealed class TenantMessageExecutionScopeFactoryShould
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Explicit_Invalid_Identity_Cannot_Fall_Back_To_Host(string? value) {
        var scopes = new Mock<IServiceScopeFactory>(MockBehavior.Strict);
        var factory = new TenantMessageExecutionScopeFactory<SchemataTenant>(scopes.Object);
        var message = new MessageContext(new Dictionary<string, string?> {
            [TenancyConstants.Messaging.TenantIdKey] = value,
        });

        await Assert.ThrowsAsync<TenantResolveException>(() => factory.CreateAsync(message).AsTask());
        scopes.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_Bootstrap_Disposal_Releases_The_Unreturned_Final_Scope(bool finalCleanupFails) {
        var bootstrapFailure = new InvalidOperationException("bootstrap cleanup");
        var finalFailure = new ApplicationException("final cleanup");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selected = new Mock<ITenantServiceScopeFactory<SchemataTenant>>(MockBehavior.Strict);
        var final = new Mock<IServiceScope>();
        var finalAsync = final.As<IAsyncDisposable>();
        finalAsync.Setup(value => value.DisposeAsync()).Returns(async () => {
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (finalCleanupFails) throw finalFailure;
        });
        selected.Setup(value => value.CreateAsync(TenantIdentity.Host, CancellationToken.None))
            .ReturnsAsync(new AsyncServiceScope(final.Object));
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        services.Setup(value => value.GetService(typeof(ITenantServiceScopeFactory<SchemataTenant>))).Returns(selected.Object);
        var bootstrap = new Mock<IServiceScope>();
        bootstrap.SetupGet(value => value.ServiceProvider).Returns(services.Object);
        bootstrap.As<IAsyncDisposable>().Setup(value => value.DisposeAsync()).Returns(ValueTask.FromException(bootstrapFailure));
        var scopes = new Mock<IServiceScopeFactory>(MockBehavior.Strict);
        scopes.Setup(value => value.CreateScope()).Returns(bootstrap.Object);
        var factory = new TenantMessageExecutionScopeFactory<SchemataTenant>(scopes.Object);

        var pending = factory.CreateAsync(null).AsTask();
        try {
            Assert.False(pending.IsCompleted);
            finalAsync.Verify(value => value.DisposeAsync(), Times.Once);
        } finally {
            completion.TrySetResult();
        }

        if (finalCleanupFails) {
            var error = await Assert.ThrowsAsync<AggregateException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(new Exception[] { bootstrapFailure, finalFailure }, error.Flatten().InnerExceptions);
        } else {
            Assert.Same(bootstrapFailure,
                await Assert.ThrowsAsync<InvalidOperationException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10))));
        }
        finalAsync.Verify(value => value.DisposeAsync(), Times.Once);
    }
}
