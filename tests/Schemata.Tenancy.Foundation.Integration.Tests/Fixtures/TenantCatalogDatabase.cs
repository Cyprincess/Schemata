using Microsoft.EntityFrameworkCore;
using Schemata.Tenancy.Skeleton.Entities;

namespace Schemata.Tenancy.Foundation.Integration.Tests.Fixtures;

internal sealed class TenantCatalogDatabase(DbContextOptions<TenantCatalogDatabase> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder model) {
        model.Entity<SchemataTenant>().Ignore(row => row.Hosts);
        model.Entity<SchemataTenantHost>();
        base.OnModelCreating(model);
    }
}
