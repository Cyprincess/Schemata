using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Dispatch;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;

namespace Microsoft.AspNetCore.Builder;

public static class TenantDispatchExtensions
{
    /// <summary>
    ///     Captures and restores tenant identity for message execution and binds the host's
    ///     <see cref="IRequestDispatcher" /> to the tenant scope when a matching factory exists.
    /// </summary>
    public static SchemataTenancyBuilder<TTenant> UseDispatch<TTenant>(this SchemataTenancyBuilder<TTenant> builder)
        where TTenant : SchemataTenant {
        builder.Services.AddSchemataMessageScopeRoot();
        builder.Services.AddSingleton<IMessageExecutionScopeFactory, TenantMessageExecutionScopeFactory<TTenant>>();
        builder.Services.TryAddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>();

        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IMessageContextPropagator, TenantMessageContextPropagator>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ITenantServiceRebinder, TenantRequestDispatcherRebinder>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<SchemataTenancyOptions>, TenantMessageScopeDefaults<TTenant>>());
        builder.Services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, services, _) => {
            services.TryAddScoped<TenantDispatcherScopeCache>();
        }));
        return builder;
    }

    private sealed class TenantMessageScopeDefaults<TTenant> : IPostConfigureOptions<SchemataTenancyOptions>
        where TTenant : SchemataTenant
    {
        public void PostConfigure(string? name, SchemataTenancyOptions options) {
            // Seed the tenant default before feature defaults, while keeping explicit tenant overrides effective.
            options.DynamicOverrides.Insert(0, static (_, services, _) =>
                services.TryAddSingleton<IMessageExecutionScopeFactory, TenantMessageExecutionScopeFactory<TTenant>>());
        }
    }

    private sealed class TenantRequestDispatcherRebinder(IEnumerable<IRequestDispatcherScopeFactory> factories) : ITenantServiceRebinder
    {
        private readonly IRequestDispatcherScopeFactory[] _factories = factories.ToArray();

        public bool TryRebind(Type serviceType, object hostInstance, IServiceProvider tenantScope, out object? rebound) {
            if (serviceType != typeof(IRequestDispatcher)) {
                rebound = null;
                return false;
            }

            for (var i = _factories.Length - 1; i >= 0; i--) {
                var factory = _factories[i];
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
        private readonly ConcurrentDictionary<IRequestDispatcherScopeFactory, Lazy<IRequestDispatcher>> _instances = new();

        public IRequestDispatcher GetOrCreate(IRequestDispatcherScopeFactory factory, IServiceProvider tenantScope) {
            var lazy = _instances.GetOrAdd(
                factory,
                static (f, scope) => new Lazy<IRequestDispatcher>(() => f.Create(scope), LazyThreadSafetyMode.ExecutionAndPublication),
                tenantScope);
            try {
                return lazy.Value;
            } catch {
                _instances.TryRemove(new KeyValuePair<IRequestDispatcherScopeFactory, Lazy<IRequestDispatcher>>(factory, lazy));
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
