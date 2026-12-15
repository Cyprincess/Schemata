using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Messaging.Skeleton.Runtime;

namespace Schemata.Messaging.Skeleton;

/// <summary>Capture entry point for <see cref="MessageContext" />, called on the sending side.</summary>
public static class MessageContexts
{
    /// <summary>
    ///     Runs every registered <see cref="IMessageContextPropagator" /> against
    ///     <paramref name="source" /> and returns the flattened result.
    /// </summary>
    /// <param name="source">The provider of the scope the message is being sent from.</param>
    public static MessageContext Capture(IServiceProvider source) {
        var items = new Dictionary<string, string?>();

        foreach (var propagator in source.GetServices<IMessageContextPropagator>()) {
            propagator.Capture(items, source);
        }

        return new(items);
    }

    public static async ValueTask<MessageContext> CaptureAsync(IServiceProvider source, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();

        if (!IsRootScope(source)) {
            var initial = Capture(source);
            var runner  = source.GetService<IMessageExecutionScopeRunner>();
            if (runner is null
             || (runner is MessageExecutionScopeRunner standard && !standard.RequiresTransition(source, initial))) {
                return initial;
            }

            return await runner.RunAsync(initial, (services, _) => ValueTask.FromResult(Capture(services)), ct);
        }

        var bootstrap = source.CreateAsyncScope();
        var disposed  = false;
        try {
            var initial = Capture(bootstrap.ServiceProvider);
            var runner  = bootstrap.ServiceProvider.GetService<IMessageExecutionScopeRunner>();

            MessageContext captured;
            if (runner is null) {
                captured = initial;
            } else if (runner is MessageExecutionScopeRunner standard
                    && !standard.RequiresTransition(bootstrap.ServiceProvider, initial)) {
                var scope = new MessageExecutionScope(bootstrap);
                await scope.RestoreAsync(initial, ct);
                captured = Capture(scope.Services);
            } else {
                // Keep the bootstrap scope alive for the full RunAsync duration so scoped custom
                // runners and their dependencies are not disposed before RunAsync finishes.
                captured = await runner.RunAsync(initial, (services, _) => ValueTask.FromResult(Capture(services)), ct);
            }

            disposed = true;
            await bootstrap.DisposeAsync();
            return captured;
        } catch (Exception error) {
            if (!disposed) {
                try {
                    await bootstrap.DisposeAsync();
                } catch (Exception cleanup) {
                    throw new AggregateException(error, cleanup);
                }
            }

            throw;
        }
    }

    private static bool IsRootScope(IServiceProvider source) {
        return source.GetService<MessageScopeIdentity>() is not { } identity
            || source.GetService<MessageScopeRoot>() is not { } root
            || ReferenceEquals(identity.Provider, root.Root);
    }
}
