using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Tenancy.Skeleton;

/// <summary>
///     Options controlling tenant service provider caching and per-tenant DI overrides.
/// </summary>
public sealed class SchemataTenancyOptions
{
    /// <summary>Default maximum number of per-tenant service providers held by the cache.</summary>
    public const int DefaultMaxCapacity = 1000;

    /// <summary>Default sliding expiration applied to cached per-tenant service providers.</summary>
    public static readonly TimeSpan DefaultSlidingExpiration = TimeSpan.FromMinutes(30);

    /// <summary>
    ///     Default expiration applied to shared cross-scope tenant lookup snapshots
    ///     (<see cref="TimeSpan.Zero" /> keeps cross-node resolution authoritative while per-request
    ///     scoped reuse stays active).
    /// </summary>
    public static readonly TimeSpan DefaultSnapshotCacheExpiration = TimeSpan.Zero;

    /// <summary>Gets or sets the sliding expiration applied to each cached per-tenant provider.</summary>
    public TimeSpan ProviderSlidingExpiration { get; set; } = DefaultSlidingExpiration;

    /// <summary>
    ///     Gets or sets the absolute expiration applied to process-local shared tenant lookup
    ///     snapshots across scopes. Defaults to <see cref="TimeSpan.Zero" /> (disabled) so
    ///     resolution remains authoritative across nodes; set a positive duration to enable
    ///     short-TTL process-local cross-request snapshot caching with generation-fenced
    ///     post-commit invalidation.
    /// </summary>
    public TimeSpan SnapshotCacheExpiration { get; set; } = DefaultSnapshotCacheExpiration;

    /// <summary>Gets or sets the maximum number of per-tenant providers retained in the cache.</summary>
    public int ProviderMaxCapacity { get; set; } = DefaultMaxCapacity;

    /// <summary>
    ///     Overrides keyed by tenant identifier applied during tenant container construction.
    /// </summary>
    public Dictionary<string, List<Action<IServiceCollection>>> TenantOverrides { get; } = [];

    /// <summary>
    ///     Dynamic overrides invoked once per tenant container with the tenant id and the root service provider;
    ///     applied after <see cref="TenantOverrides" />.
    /// </summary>
    public List<Action<string, IServiceCollection, IServiceProvider>> DynamicOverrides { get; } = [];
}
