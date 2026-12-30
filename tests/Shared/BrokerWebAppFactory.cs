using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;


namespace Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;

public abstract class BrokerWebAppFactory<TEntryPoint> : WebApplicationFactory<TEntryPoint> where TEntryPoint : class
{
    private readonly Stack<Func<Task>> _cleanup = new();
    private IHost? _startingHost;
    private bool _hostCleanupRegistered;
    private bool _disposing;

    private protected BrokerPair? OwnedBroker { get; set; }

    protected WebApplicationFactory<TEntryPoint>? Worker { get; private set; }

    private protected abstract WebApplicationFactory<TEntryPoint> CreateWorker(BrokerPair broker);

    protected internal T Own<T>(T resource) where T : IDisposable {
        Own(_ => {
            resource.Dispose();
            return Task.CompletedTask;
        });
        return resource;
    }

    internal void Own(Func<CancellationToken, Task> stop) =>
        _cleanup.Push(() => BrokerPair.BoundedCleanupAsync(stop));

    protected static void DisableHostedServices(IServiceCollection services, Assembly assembly) {
        for (var i = services.Count - 1; i >= 0; i--) {
            var registration = services[i];
            if (registration.ServiceType != typeof(IHostedService)) continue;

            var implementation = registration.ImplementationType ?? registration.ImplementationFactory?.Method.DeclaringType;
            if (implementation?.Assembly == assembly) services.RemoveAt(i);
        }
    }

    protected sealed override IHost CreateHost(IHostBuilder builder) =>
        Task.Run(() => StartHostAsync(builder)).GetAwaiter().GetResult();

    private async Task<IHost> StartHostAsync(IHostBuilder builder) {
        using var startup = new CancellationTokenSource(BrokerPair.Timeout);
        var host = _startingHost = builder.Build();
        _cleanup.Push(DisposeHostAsync);
        _hostCleanupRegistered = true;

        startup.Token.ThrowIfCancellationRequested();
        await host.StartAsync(startup.Token).WaitAsync(startup.Token);
        if (OwnedBroker is { } broker) {
            startup.Token.ThrowIfCancellationRequested();
            var workerFactory = Worker = CreateWorker(broker);
            _cleanup.Push(() => workerFactory.DisposeAsync().AsTask());
            var worker = BrokerPair.GetWorker(workerFactory.Services);
            await broker.WaitForWorkerReadyAsync(BrokerPair.GetExecution(worker), BrokerPair.Timeout, startup.Token);
        }

        _startingHost = null;
        return host;
    }

    public sealed override async ValueTask DisposeAsync() {
        if (_disposing) return;
        _disposing = true;

        if (!_hostCleanupRegistered) _cleanup.Push(DisposeHostAsync);
        Worker = null;
        OwnedBroker = null;
        try {
            await BrokerPair.CleanupAsync(null, _cleanup);
        } finally {
            _cleanup.Clear();
        }
    }

    private Task DisposeHostAsync() {
        if (_startingHost is not { } host) return DisposeFactoryAsync();

        _startingHost = null;
        return BrokerPair.CleanupAsync(null, [
            () => BrokerPair.BoundedCleanupAsync(host.StopAsync),
            () => BrokerPair.BoundedCleanupAsync(_ => {
                host.Dispose();
                return Task.CompletedTask;
            }),
            DisposeFactoryAsync,
        ]);
    }

    private Task DisposeFactoryAsync() => BrokerPair.BoundedCleanupAsync(_ => base.DisposeAsync().AsTask());
}

internal static class BrokerWebAppFactoryExtensions
{
    internal static async Task RunAsync<TEntryPoint>(
        this BrokerWebAppFactory<TEntryPoint>? factory, Func<CancellationToken, Task> run,
        BrokerWebAppFactory<TEntryPoint>? companion = null
    ) where TEntryPoint : class {
        var startup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task lifetime;
        using (var deadline = new CancellationTokenSource(BrokerPair.Timeout))
        using (deadline.Token.Register(() => startup.TrySetResult(false))) {
            lifetime = Task.Run(RunOwnedAsync);
            if (!await startup.Task) {
                // A synchronous build can still return resources. Only the lifetime task may tear them down.
                _ = lifetime.ContinueWith(
                    static task => Console.Error.WriteLine("Broker test cleanup after startup timeout failed: {0}", task.Exception),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                throw new TimeoutException("Broker test hosts did not finish starting.");
            }
        }

        await lifetime;

        async Task RunOwnedAsync() {
            Exception? primary = null;
            try {
                if (factory is not null && !startup.Task.IsCompleted) _ = factory.Services;
                if (companion is not null && !startup.Task.IsCompleted) _ = companion.Services;
                if (!startup.TrySetResult(true)) return;

                using var budget = new CancellationTokenSource(BrokerPair.Timeout + BrokerPair.Timeout);
                var ct = budget.Token;
                var body = Task.Run(() => run(ct), ct);
                try {
                    await body.WaitAsync(ct);
                } catch (OperationCanceledException deadline) when (deadline.CancellationToken == ct && ct.IsCancellationRequested) {
                    using var drain = new CancellationTokenSource(BrokerPair.Timeout);
                    try {
                        await body.WaitAsync(drain.Token);
                    } catch (OperationCanceledException stalled) when (stalled.CancellationToken == drain.Token) {
                        _ = body.ContinueWith(
                            static task => _ = task.Exception, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        throw new AggregateException(deadline, new TimeoutException("The test body did not stop after cancellation."));
                    }

                    throw;
                }
            } catch (Exception error) {
                primary = error;
                startup.TrySetResult(true);
                throw;
            } finally {
                await BrokerPair.CleanupAsync(primary, DisposeFactories());
            }
        }

        IEnumerable<Func<Task>> DisposeFactories() {
            if (companion is not null) yield return () => companion.DisposeAsync().AsTask();
            if (factory is not null) yield return () => factory.DisposeAsync().AsTask();
        }
    }
}
