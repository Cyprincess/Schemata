using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Messaging;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;

namespace Microsoft.AspNetCore.Builder;

public static class TenantMessagingExtensions
{
    /// <summary>
    ///     Enables tenant-scoped message execution: inbound requests run inside the tenant's
    ///     execution scope through a tenant-bound <see cref="InProcessRequestDispatcher" />, and
    ///     outbound <see cref="IRequestDispatcher" />, <see cref="ICommandDispatcher" />, and
    ///     <see cref="IQueryDispatcher" /> resolutions rebind recognized framework dispatchers to
    ///     the active tenant scope while leaving absent slots and custom host dispatchers intact.
    /// </summary>
    public static SchemataTenancyBuilder<TTenant> UseMessaging<TTenant>(this SchemataTenancyBuilder<TTenant> builder)
        where TTenant : SchemataTenant {
        builder.Services.AddSchemataMessageScopeRoot();
        builder.Services.AddSingleton<IMessageExecutionScopeFactory, TenantMessageExecutionScopeFactory<TTenant>>();
        builder.Services.TryAddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>();

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessageContextPropagator, TenantMessageContextPropagator>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ITenantServiceRebinder, TenantRequestDispatcherRebinder>());
        builder.Services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, services, _) => {
            services.TryAddScoped<InProcessRequestDispatcher>();
            services.TryAddScoped<TenantDispatcherScopeCache>();
        }));
        return builder;
    }

    private sealed class TenantRequestDispatcherRebinder(IEnumerable<IRequestDispatcherScopeFactory> factories) : ITenantServiceRebinder
    {
        private readonly IRequestDispatcherScopeFactory[] _factories = factories.ToArray();

        public bool TryRebind(Type serviceType, object hostInstance, IServiceProvider tenantScope, out object? rebound) {
            if (serviceType != typeof(IRequestDispatcher)
             && serviceType != typeof(ICommandDispatcher)
             && serviceType != typeof(IQueryDispatcher)) {
                rebound = null;
                return false;
            }

            if (hostInstance is InProcessRequestDispatcher) {
                rebound = tenantScope.GetRequiredService<InProcessRequestDispatcher>();
                return true;
            }

            foreach (var factory in _factories) {
                if (factory.Matches(hostInstance)) {
                    rebound = tenantScope.GetRequiredService<TenantDispatcherScopeCache>().GetOrCreate(factory, tenantScope);
                    return true;
                }
            }

            rebound = null;
            return false;
        }
    }

    private sealed class TenantDispatcherScopeCache : IDisposable, IAsyncDisposable
    {
        private readonly ConcurrentDictionary<IRequestDispatcherScopeFactory, Lazy<object>> _instances = new();

        public object GetOrCreate(IRequestDispatcherScopeFactory factory, IServiceProvider tenantScope) {
            var lazy = _instances.GetOrAdd(
                factory,
                f => new Lazy<object>(() => f.Create(tenantScope), LazyThreadSafetyMode.ExecutionAndPublication));
            try {
                return lazy.Value;
            } catch {
                _instances.TryRemove(new KeyValuePair<IRequestDispatcherScopeFactory, Lazy<object>>(factory, lazy));
                throw;
            }
        }

        public void Dispose() {
            foreach (var lazy in _instances.Values) {
                if (!lazy.IsValueCreated) {
                    continue;
                }

                if (lazy.Value is IDisposable disposable) {
                    disposable.Dispose();
                } else if (lazy.Value is IAsyncDisposable) {
                    throw new InvalidOperationException(
                        $"'{lazy.Value.GetType()}' type only implements IAsyncDisposable. Use DisposeAsync to dispose the container.");
                }
            }

            _instances.Clear();
        }

        public async ValueTask DisposeAsync() {
            foreach (var lazy in _instances.Values) {
                if (!lazy.IsValueCreated) {
                    continue;
                }

                if (lazy.Value is IAsyncDisposable asyncDisposable) {
                    await asyncDisposable.DisposeAsync();
                } else if (lazy.Value is IDisposable disposable) {
                    disposable.Dispose();
                }
            }

            _instances.Clear();
        }
    }
}
