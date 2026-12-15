using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton.Entities;

namespace Schemata.Tenancy.Foundation.Handlers;

/// <summary>Finds a tenant by its unique identifier.</summary>
/// <typeparam name="TTenant">The tenant entity type.</typeparam>
/// <typeparam name="TTenantHost">The tenant-host entity type.</typeparam>
public sealed class FindTenantByIdHandler<TTenant, TTenantHost>(
    IServiceProvider             services,
    TenantSnapshotCache<TTenant> snapshots
)
    where TTenant : SchemataTenant
    where TTenantHost : SchemataTenantHost
{
    public async Task<TTenant?> HandleAsync(Guid identifier, CancellationToken ct = default) {
        if (snapshots.TryGetById(identifier, out var cached)) {
            return cached;
        }

        var version = snapshots.CaptureVersion();
        await using var tenants = services.GetRequiredService<IRepository<TTenant>>();
        var tenant = await tenants.SingleOrDefaultAsync(q => q.Where(t => t.Uid == identifier), ct);
        if (tenant is not null) {
            snapshots.TrySet(tenant, version);
        }

        return tenant;
    }
}
