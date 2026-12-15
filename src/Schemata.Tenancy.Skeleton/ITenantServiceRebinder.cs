using System;

namespace Schemata.Tenancy.Skeleton;

/// <summary>
///     Rebinds a host-resolved service instance to a tenant scope when a framework service
///     must execute against tenant-scoped dependencies.
/// </summary>
public interface ITenantServiceRebinder
{
    bool TryRebind(Type serviceType, object hostInstance, IServiceProvider tenantScope, out object? rebound);
}
