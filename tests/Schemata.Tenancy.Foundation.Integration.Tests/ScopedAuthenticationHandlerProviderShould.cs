using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Tenancy.Foundation.State;
using Xunit;

namespace Schemata.Tenancy.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ScopedAuthenticationHandlerProviderShould
{
    private const string SchemeName = "probe";

    [Fact]
    public async Task Create_And_Initialize_The_Handler_From_The_Explicit_Provider() {
        var       origin        = new HandlerOrigin();
        using var explicitScope = new ServiceCollection().AddSingleton(origin).BuildServiceProvider();
        var       ambient       = new Mock<IServiceProvider>();
        var       context       = new DefaultHttpContext { RequestServices = ambient.Object };
        var       provider      = new ScopedAuthenticationHandlerProvider(explicitScope, Schemes());

        var handler = Assert.IsType<ProbeHandler>(await provider.GetHandlerAsync(context, SchemeName));

        Assert.Same(origin, handler.Origin);
        Assert.Same(context, handler.Context);
        Assert.Equal(SchemeName, handler.Scheme?.Name);
        ambient.Verify(value => value.GetService(It.IsAny<Type>()), Times.Never);
        ambient.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_First_Lookups_Await_One_Initialized_Handler(bool deferredScheme) {
        var timeout = TimeSpan.FromSeconds(10);
        var allowScheme = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initializing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowInitialization = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var schemes = new Mock<IAuthenticationSchemeProvider>();
        schemes.Setup(value => value.GetSchemeAsync(SchemeName))
            .Returns(async () => {
                if (deferredScheme) await allowScheme.Task.WaitAsync(timeout);
                return new AuthenticationScheme(SchemeName, null, typeof(ProbeHandler));
            });

        var origin = new HandlerOrigin {
            WaitForInitialization = () => {
                initializing.TrySetResult();
                return allowInitialization.Task.WaitAsync(timeout);
            },
        };
        using var explicitScope = new ServiceCollection().AddSingleton(origin).BuildServiceProvider();
        var       provider      = new ScopedAuthenticationHandlerProvider(explicitScope, schemes.Object);
        var       context       = new DefaultHttpContext { RequestServices = explicitScope };

        var first  = provider.GetHandlerAsync(context, SchemeName);
        var second = provider.GetHandlerAsync(context, SchemeName);
        try {
            if (deferredScheme) {
                Assert.False(first.IsCompleted);
                Assert.False(second.IsCompleted);
            }
            allowScheme.TrySetResult();
            await initializing.Task.WaitAsync(timeout);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
        } finally {
            allowScheme.TrySetResult();
            allowInitialization.TrySetResult();
        }

        var handlers = await Task.WhenAll(first, second).WaitAsync(timeout);

        var handler = Assert.IsType<ProbeHandler>(handlers[0]);
        Assert.Same(handler, handlers[1]);
        Assert.Same(context, handler.Context);
        Assert.Equal(SchemeName, handler.Scheme?.Name);
        schemes.Verify(value => value.GetSchemeAsync(SchemeName), Times.Once);
    }

    private static IAuthenticationSchemeProvider Schemes() {
        var schemes = new Mock<IAuthenticationSchemeProvider>();
        schemes.Setup(value => value.GetSchemeAsync(SchemeName))
            .ReturnsAsync(new AuthenticationScheme(SchemeName, null, typeof(ProbeHandler)));
        return schemes.Object;
    }

    private sealed class HandlerOrigin
    {
        public Func<Task>? WaitForInitialization { get; init; }
    }

    private sealed class ProbeHandler(HandlerOrigin origin) : IAuthenticationHandler
    {
        public HandlerOrigin Origin { get; } = origin;

        public AuthenticationScheme? Scheme { get; private set; }

        public HttpContext? Context { get; private set; }

        public async Task InitializeAsync(AuthenticationScheme scheme, HttpContext context) {
            if (Origin.WaitForInitialization is { } wait) await wait();
            Scheme  = scheme;
            Context = context;
        }

        public Task<AuthenticateResult> AuthenticateAsync() {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        public Task ChallengeAsync(AuthenticationProperties? properties) {
            return Task.CompletedTask;
        }

        public Task ForbidAsync(AuthenticationProperties? properties) {
            return Task.CompletedTask;
        }
    }
}
