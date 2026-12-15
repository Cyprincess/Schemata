using System;

namespace Schemata.Tenancy.Skeleton;

/// <summary>
///     Exposes the cache-lease callback attached to a cached tenant provider so nested
///     scopes pin the owning cache entry independently.
/// </summary>
public interface ILeaseAwareServiceProvider
{
    /// <summary>
    ///     Gets or sets the delegate that acquires a lease on the owning cache entry for a
    ///     new scope.
    /// </summary>
    Func<ITenantProviderLease?>? LeaseSource { get; set; }
}
