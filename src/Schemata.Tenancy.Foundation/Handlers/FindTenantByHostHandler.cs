using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton.Entities;

namespace Schemata.Tenancy.Foundation.Handlers;

/// <summary>Resolves a tenant through a normalized host-name association.</summary>
/// <typeparam name="TTenant">The tenant entity type.</typeparam>
/// <typeparam name="TTenantHost">The tenant-host entity type.</typeparam>
public sealed class FindTenantByHostHandler<TTenant, TTenantHost>(
    IServiceProvider             services,
    TenantSnapshotCache<TTenant> snapshots
)
    where TTenant : SchemataTenant
    where TTenantHost : SchemataTenantHost
{
    public async Task<TTenant?> HandleAsync(string host, CancellationToken ct = default) {
        var normalized = TenantHostNormalizer.Normalize(host);
        if (normalized is null) {
            return null;
        }

        if (snapshots.TryGetByHost(normalized, out var cached)) {
            return cached;
        }

        var version = snapshots.CaptureVersion();
        await using var hosts = services.GetRequiredService<IRepository<TTenantHost>>();
        var match = await hosts.SingleOrDefaultAsync(q => q.Where(h => h.Host == normalized), ct);
        if (match?.Parent is null) {
            return null;
        }

        await using var tenants = services.GetRequiredService<IRepository<TTenant>>();
        var tenant = await tenants.SingleOrDefaultAsync(q => q.Where(t => t.CanonicalName == match.Parent), ct);
        if (tenant is not null) {
            snapshots.TrySet(tenant, version, normalized);
        }

        return tenant;
    }
}
