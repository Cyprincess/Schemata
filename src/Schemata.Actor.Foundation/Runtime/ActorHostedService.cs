using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Schemata.Actor.Skeleton;

namespace Schemata.Actor.Foundation.Runtime;

internal sealed class ActorHostedService(IServiceProvider services, IHostApplicationLifetime lifetime) : IHostedService, IDisposable
{
    private CancellationTokenRegistration _stopping;
    private readonly CancellationTokenSource _collection = new();
    private IActorSystemLifetime? _runtime;
    private Task? _collector;

    public async Task StartAsync(CancellationToken cancellationToken) {
        var runtime = await ResolveRuntimeAsync();
        _runtime = runtime;
        _stopping = lifetime.ApplicationStopping.Register(() => runtime.BeginShutdown());
        _collector = runtime.CollectIdleAsync(_collection.Token);
    }

    private async ValueTask<IActorSystemLifetime> ResolveRuntimeAsync() {
        if (services.GetService<IActorSystemLifetime>() is { } lifetime) return lifetime;

        await using var scope = services.CreateAsyncScope();
        return scope.ServiceProvider.GetRequiredService<IActorSystem>() switch {
            IActorSystemLifetime runtime => runtime,
            { } scoped when scoped.GetType() is { IsGenericType: true } type
                         && type.GetGenericTypeDefinition() == typeof(ScopedActorSystem<>)
                         && services.GetKeyedService<IActorSystem>(typeof(ScopedActorSystem<>)) is IActorSystemLifetime keyed => keyed,
            _ => throw new InvalidOperationException("The actor system does not expose its lifetime."),
        };
    }

    public async Task StopAsync(CancellationToken cancellationToken) {
        if (_runtime is not { } runtime) return;

        _collection.Cancel();
        Exception? failure = null;
        try {
            if (_collector is not null) await _collector;
        } catch (OperationCanceledException) when (_collection.IsCancellationRequested) { }
        catch (Exception error) { failure = error; }
        try { await runtime.ShutdownAsync(cancellationToken); }
        catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    public void Dispose() {
        _stopping.Dispose();
        _collection.Cancel();
        _collection.Dispose();
    }
}
