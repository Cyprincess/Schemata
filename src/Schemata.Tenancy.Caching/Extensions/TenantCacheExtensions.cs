using System;
using System.Collections.Generic;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Caching.Skeleton;
using Schemata.Tenancy.Caching;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.State;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Extension methods composing per-tenant cache outlets on the tenancy builder.</summary>
public static class TenantCacheExtensions
{
    /// <summary>
    ///     Activates host and tenant cache partitions over the keyed backend selected by the host.
    /// </summary>
    public static SchemataTenancyBuilder<TTenant> UseCache<TTenant>(
        this SchemataTenancyBuilder<TTenant> builder
    ) where TTenant : SchemataTenant {
        return builder.UseCache(static _ => { });
    }

    /// <summary>
    ///     Activates cache partitioning and composes each tenant outlet through the dynamic tenant
    ///     overrides. An outlet not declared by <paramref name="configure" /> shares the host's
    ///     keyed backend under the verified tenant partition.
    /// </summary>
    public static SchemataTenancyBuilder<TTenant> UseCache<TTenant>(
        this SchemataTenancyBuilder<TTenant> builder,
        Action<TenantCacheBuilder<TTenant>> configure
    ) where TTenant : SchemataTenant {
        ArgumentNullException.ThrowIfNull(configure);

        builder.Services.AddSingleton<ICacheKeyNormalizer>(new TenantCacheKeyNormalizer(TenantIdentity.Host));
        builder.Services.Configure<TenantCacheOptions<TTenant>>(options => options.Configurators.Add(configure));
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<
            IConfigureOptions<SchemataTenancyOptions>,
            TenantCacheDynamicOverrideSetup<TTenant>>());
        return builder;
    }

    /// <summary>
    ///     Registers the closed tenant <see cref="IDistributedCache" /> for the Session
    ///     closure: a <see cref="SessionCache" /> over this builder's outlet, so native
    ///     session entries share the tenant namespace while staying framed away from business
    ///     cache keys. The outlet mode must be declared first — a builder without
    ///     <see cref="TenantCacheBuilder{TTenant}.UseShared" /> or
    ///     <see cref="TenantCacheBuilder{TTenant}.UseDedicated" /> has no outlet to bind.
    /// </summary>
    /// <exception cref="InvalidOperationException">No outlet mode was declared first.</exception>
    public static TenantCacheBuilder<TTenant> UseSessionCache<TTenant>(this TenantCacheBuilder<TTenant> builder)
        where TTenant : SchemataTenant {
        if (!builder.HasOutlet) {
            throw new InvalidOperationException(
                $"Tenant session cache for '{builder.TenantUid:N}' requires a declared cache outlet; call UseShared or UseDedicated before UseSessionCache.");
        }

        builder.Services.TryAddKeyedSingleton<IDistributedCache>(
            TenantStateKeys.SessionCache,
            static (sp, _) => new SessionCache(sp.GetRequiredService<ICacheProvider>(), sp));
        var tenantUid = builder.TenantUid;
        builder.Services.TryAddSingleton(sp => new TenantSessionCacheBinding(
            tenantUid,
            sp.GetRequiredKeyedService<IDistributedCache>(TenantStateKeys.SessionCache)));
        builder.Services.TryAddSingleton<IDistributedCache>(
            static sp => sp.GetRequiredKeyedService<IDistributedCache>(TenantStateKeys.SessionCache));
        return builder;
    }

    private sealed class TenantCacheOptions<TTenant>
        where TTenant : SchemataTenant
    {
        public List<Action<TenantCacheBuilder<TTenant>>> Configurators { get; } = [];
    }

    private sealed class TenantCacheDynamicOverrideSetup<TTenant>(
        IOptions<TenantCacheOptions<TTenant>> cacheOptions
    ) : IConfigureOptions<SchemataTenancyOptions>
        where TTenant : SchemataTenant
    {
        public void Configure(SchemataTenancyOptions options) {
            options.DynamicOverrides.Add((identifier, services, root) => {
                if (!Guid.TryParse(identifier, out var uid) || uid == Guid.Empty) {
                    throw new InvalidOperationException(
                        $"Tenant caches require a non-empty verified tenant identifier; tenant '{identifier}' has none.");
                }

                var cache = new TenantCacheBuilder<TTenant>(services, uid);
                foreach (var configure in cacheOptions.Value.Configurators) {
                    configure(cache);
                }

                if (!cache.HasOutlet) {
                    cache.UseShared(root.GetRequiredKeyedService<ICacheBackend>(CacheServiceKeys.Backend));
                }
            });
        }
    }
}
