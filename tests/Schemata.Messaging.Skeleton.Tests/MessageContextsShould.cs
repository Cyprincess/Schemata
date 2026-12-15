using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Messaging.Skeleton.Runtime;
using Xunit;

namespace Schemata.Messaging.Skeleton.Tests;

[Trait("Layer", "Unit")]
public class MessageContextsShould
{
    [Fact]
    public async Task CaptureAsync_FromActiveChildScope_CreatesNoAdditionalScopesAndPreservesScopedState() {
        var scopeFactoryCalls = 0;
        var runnerScopeCalls = 0;

        await using var root = new ServiceCollection()
            .AddInProcessRequestDispatcher()
            .AddScoped<CorrelationState>()
            .AddScoped<IMessageContextPropagator, CorrelationPropagator>()
            .AddSingleton<IMessageExecutionScopeFactory>(sp => new CountingScopeFactory(sp.GetRequiredService<IServiceScopeFactory>(), () => runnerScopeCalls++))
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using var scope = root.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CorrelationState>().Value = "req-123";

        var spiedScope = new SpyChildScopeProvider(
            scope.ServiceProvider,
            () => scopeFactoryCalls++);

        var captured = await MessageContexts.CaptureAsync(spiedScope);

        Assert.Equal("req-123", captured.Items["corr"]);
        Assert.Equal(0, scopeFactoryCalls);
        Assert.Equal(0, runnerScopeCalls);
    }

    [Fact]
    public async Task CaptureAsync_FromDecoratedActiveChildScope_ServiceProviderOnly_PreservesScopedState() {
        var scopeFactoryCalls = 0;

        await using var root = new ServiceCollection()
            .AddInProcessRequestDispatcher()
            .AddScoped<CorrelationState>()
            .AddScoped<IMessageContextPropagator, CorrelationPropagator>()
            .AddSingleton<IMessageExecutionScopeFactory>(sp => new CountingScopeFactory(sp.GetRequiredService<IServiceScopeFactory>(), () => scopeFactoryCalls++))
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using var scope = root.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CorrelationState>().Value = "decorated-child-123";

        var decorated = new ServiceProviderOnlyWrapper(scope.ServiceProvider);
        var captured = await MessageContexts.CaptureAsync(decorated);

        Assert.Equal("decorated-child-123", captured.Items["corr"]);
        Assert.Equal(0, scopeFactoryCalls);
    }

    [Fact]
    public async Task CaptureAsync_FromDecoratedValidatedRootProvider_UsesBootstrapScope() {
        var scopeCount = 0;
        var events = new List<string>();
        await using var root = new ServiceCollection()
            .AddInProcessRequestDispatcher()
            .AddScoped<IMessageContextPropagator>(_ => new LifecyclePropagator(events))
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var decoratedRoot = new SpyChildScopeProvider(root, () => scopeCount++);
        var captured = await MessageContexts.CaptureAsync(decoratedRoot);

        Assert.Equal("captured", captured.Items["prop.lifecycle"]);
        Assert.Equal(["capture:False", "restore", "capture:True"], events);
        Assert.Equal(1, scopeCount);
    }

    [Fact]
    public async Task CaptureAsync_FromInjectedRootProvider_WithValidateScopes_UsesSingleScope() {
        var scopeCount = 0;
        var events = new List<string>();
        await using var root = new ServiceCollection()
            .AddInProcessRequestDispatcher()
            .AddSingleton<SingletonSender>()
            .AddScoped<IMessageContextPropagator>(_ => new LifecyclePropagator(events))
            .AddSingleton<IMessageExecutionScopeFactory>(sp => new CountingScopeFactory(sp.GetRequiredService<IServiceScopeFactory>(), () => scopeCount++))
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var sender = root.GetRequiredService<SingletonSender>();
        var captured = await sender.CaptureAsync();

        Assert.Equal("captured", captured.Items["prop.lifecycle"]);
        Assert.Equal(["capture:False", "restore", "capture:True"], events);
        Assert.Equal(0, scopeCount);
    }

    [Fact]
    public async Task CaptureAsync_FromInjectedRootProvider_WithoutScopeRootMarker_WithValidateScopes_Succeeds() {
        var events = new List<string>();
        await using var root = new ServiceCollection()
            .AddSingleton<SingletonSender>()
            .AddScoped<IMessageContextPropagator>(_ => new LifecyclePropagator(events))
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var sender = root.GetRequiredService<SingletonSender>();
        var captured = await sender.CaptureAsync();

        Assert.Equal("captured", captured.Items["prop.lifecycle"]);
        Assert.Equal(["capture:False", "restore", "capture:True"], events);
    }

    [Fact]
    public async Task CaptureAsync_FromRootWithStandardRunner_UsesSingleScope() {
        var scopeCount = 0;
        var events = new List<string>();
        await using var root = new ServiceCollection()
            .AddInProcessRequestDispatcher()
            .AddScoped<IMessageContextPropagator>(_ => new LifecyclePropagator(events))
            .AddSingleton<IMessageExecutionScopeFactory>(sp => new CountingScopeFactory(sp.GetRequiredService<IServiceScopeFactory>(), () => scopeCount++))
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var countingRoot = new CountingRootProvider(root, () => scopeCount++);
        var captured = await MessageContexts.CaptureAsync(countingRoot);

        Assert.Equal("captured", captured.Items["prop.lifecycle"]);
        Assert.Equal(["capture:False", "restore", "capture:True"], events);
        Assert.Equal(1, scopeCount);
    }

    [Fact]
    public async Task CaptureAsync_FromRootWithScopedDisposableRunner_KeepsBootstrapAliveUntilRunAsyncFinishes() {
        var events = new List<string>();
        await using var root = new ServiceCollection()
            .AddInProcessRequestDispatcher()
            .AddScoped<IMessageContextPropagator>(_ => new CountingPropagator("initial"))
            .AddScoped<IMessageExecutionScopeRunner>(_ => new ScopedDisposableRunner(events))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var captured = await MessageContexts.CaptureAsync(root);

        Assert.Equal("initial", captured.Items["prop.value"]);
        Assert.Equal(["run-start", "run-end", "runner-disposed"], events);
    }

    [Fact]
    public async Task CaptureAsync_FromRootWithCustomRunner_TransitionsThroughRunner() {
        var events = new List<string>();
        var runner = new Mock<IMessageExecutionScopeRunner>();
        using var targetProvider = new ServiceCollection()
            .AddScoped<IMessageContextPropagator>(_ => new CountingPropagator("tenant-target"))
            .BuildServiceProvider();

        runner.Setup(r => r.RunAsync(
                It.IsAny<MessageContext?>(),
                It.IsAny<Func<IServiceProvider, CancellationToken, ValueTask<MessageContext>>>(),
                It.IsAny<CancellationToken>()))
            .Returns<MessageContext?, Func<IServiceProvider, CancellationToken, ValueTask<MessageContext>>, CancellationToken>(
                async (initial, work, ct) => {
                    events.Add($"runner:{initial?.Items["prop.value"]}");
                    await using var targetScope = targetProvider.CreateAsyncScope();
                    return await work(targetScope.ServiceProvider, ct);
                });

        await using var root = new ServiceCollection()
            .AddInProcessRequestDispatcher()
            .AddScoped<IMessageContextPropagator>(_ => new CountingPropagator("host-initial"))
            .AddSingleton(runner.Object)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var captured = await MessageContexts.CaptureAsync(root);

        Assert.Equal(["runner:host-initial"], events);
        Assert.Equal("tenant-target", captured.Items["prop.value"]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CaptureAsync_Uses_The_Bound_Factory_When_DI_Has_No_Matching_Factory(bool fromRoot, bool registerOtherFactory) {
        var target = new ServiceCollection();
        target.AddScoped<IMessageContextPropagator>(_ => new CountingPropagator("target"));
        await using var destination = target.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var services = new ServiceCollection()
            .AddSchemataMessageScopeRoot()
            .AddScoped<IMessageContextPropagator>(_ => new CountingPropagator("sender"))
            .AddScoped<IMessageExecutionScopeRunner>(_ => new MessageExecutionScopeRunner(
                new TransitionScopeFactory(destination.GetRequiredService<IServiceScopeFactory>())));
        if (registerOtherFactory) {
            services.AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>();
        }

        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = root.CreateAsyncScope();
        var captured = await MessageContexts.CaptureAsync(fromRoot ? root : scope.ServiceProvider);

        Assert.Equal("target", captured.Items["prop.value"]);
    }

    [Fact]
    public async Task CaptureAsync_FromRootWithoutRunner_CapturesInSingleBootstrapScope() {
        await using var root = new ServiceCollection()
            .AddInProcessRequestDispatcher()
            .AddScoped<IMessageContextPropagator>(_ => new CountingPropagator("standalone"))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        var captured = await MessageContexts.CaptureAsync(root);

        Assert.Equal("standalone", captured.Items["prop.value"]);
    }

    [Fact]
    public async Task CaptureAsync_WhenRunnerResolutionThrows_DisposesBootstrapAndAggregatesFailures() {
        var disposed = false;
        var root = new FailingBootstrapProvider(
            () => new InvalidOperationException("runner resolution failed"),
            () => {
                disposed = true;
                return ValueTask.FromException(new InvalidOperationException("bootstrap disposal failed"));
            });

        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => MessageContexts.CaptureAsync(root).AsTask());

        Assert.True(disposed);
        Assert.Equal(2, aggregate.InnerExceptions.Count);
        Assert.Equal("runner resolution failed", aggregate.InnerExceptions[0].Message);
        Assert.Equal("bootstrap disposal failed", aggregate.InnerExceptions[1].Message);
    }

    private sealed class SingletonSender(IServiceProvider services)
    {
        public ValueTask<MessageContext> CaptureAsync(CancellationToken ct = default) =>
            MessageContexts.CaptureAsync(services, ct);
    }

    private sealed class CorrelationState
    {
        public string Value { get; set; } = "default";
    }

    private sealed class CorrelationPropagator(CorrelationState state) : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            items["corr"] = state.Value;
        }

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScopedDisposableRunner(List<string> events) : IMessageExecutionScopeRunner, IAsyncDisposable
    {
        private bool _disposed;

        public async ValueTask<T> RunAsync<T>(
            MessageContext? context,
            Func<IServiceProvider, CancellationToken, ValueTask<T>> work,
            CancellationToken ct = default
        ) {
            Assert.False(_disposed);
            events.Add("run-start");
            using var target = new ServiceCollection()
                .AddScoped<IMessageContextPropagator>(_ => new CountingPropagator(context?.Items["prop.value"] ?? string.Empty))
                .BuildServiceProvider();
            var result = await work(target, ct);
            Assert.False(_disposed);
            events.Add("run-end");
            return result;
        }

        public ValueTask DisposeAsync() {
            _disposed = true;
            events.Add("runner-disposed");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CountingPropagator(string value) : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            items["prop.value"] = value;
        }

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class LifecyclePropagator(List<string> events) : IMessageContextPropagator
    {
        private bool _restored;

        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            events.Add($"capture:{_restored}");
            items["prop.lifecycle"] = "captured";
        }

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            _restored = true;
            events.Add("restore");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ServiceProviderOnlyWrapper(IServiceProvider inner) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IServiceProvider) ? this : inner.GetService(serviceType);
    }

    private sealed class TransitionScopeFactory(IServiceScopeFactory scopes) : IMessageExecutionScopeFactory
    {
        public ValueTask<MessageExecutionScope> CreateAsync(MessageContext? context, CancellationToken ct = default) =>
            ValueTask.FromResult(new MessageExecutionScope(scopes.CreateAsyncScope()));
    }

    private sealed class SpyChildScopeProvider(
        IServiceProvider inner,
        Action           onCreateScope
    ) : IServiceProvider, IServiceScope, IServiceScopeFactory
    {
        public IServiceProvider ServiceProvider => this;

        public IServiceScope CreateScope() {
            onCreateScope();
            return inner.GetRequiredService<IServiceScopeFactory>().CreateScope();
        }

        public object? GetService(Type serviceType) {
            if (serviceType == typeof(IServiceScopeFactory) || serviceType == typeof(IServiceProvider)) {
                return this;
            }
            return inner.GetService(serviceType);
        }

        public void Dispose() { }
    }


    private sealed class FailingBootstrapProvider(
        Func<Exception>  runnerFailure,
        Func<ValueTask>  onDisposeAsync
    ) : IServiceProvider, IServiceScope, IAsyncDisposable, IServiceScopeFactory
    {
        public IServiceProvider ServiceProvider => this;

        public IServiceScope CreateScope() => this;

        public object? GetService(Type serviceType) {
            if (serviceType == typeof(IServiceScopeFactory)) {
                return this;
            }
            if (serviceType == typeof(IEnumerable<IMessageContextPropagator>)) {
                return Array.Empty<IMessageContextPropagator>();
            }
            if (serviceType == typeof(IMessageExecutionScopeRunner)) {
                throw runnerFailure();
            }
            return null;
        }

        public void Dispose() { }

        public ValueTask DisposeAsync() => onDisposeAsync();
    }

    private sealed class CountingRootProvider(IServiceProvider inner, Action onCreateScope)
        : IServiceProvider, IServiceScopeFactory
    {
        public IServiceScope CreateScope() {
            onCreateScope();
            return inner.GetRequiredService<IServiceScopeFactory>().CreateScope();
        }

        public object? GetService(Type serviceType) {
            if (serviceType == typeof(IServiceScopeFactory)) {
                return this;
            }
            if (serviceType == typeof(IMessageExecutionScopeRunner)) {
                return new MessageExecutionScopeRunner(
                    inner.GetRequiredService<IMessageExecutionScopeFactory>());
            }
            if (serviceType == typeof(IMessageExecutionScopeFactory)) {
                return new MessageExecutionScopeFactory(this);
            }
            return inner.GetService(serviceType);
        }
    }

    private sealed class CountingScopeFactory(IServiceScopeFactory inner, Action onCreate)
        : IMessageExecutionScopeFactory
    {
        public ValueTask<MessageExecutionScope> CreateAsync(MessageContext? context, CancellationToken ct = default) {
            onCreate();
            return ValueTask.FromResult(new MessageExecutionScope(inner.CreateAsyncScope()));
        }

        public bool RequiresTransition(IServiceProvider scope, MessageContext context) => false;
    }
}
