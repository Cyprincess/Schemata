# Multi-tenancy

Resolve a request to a catalog tenant and inspect the selected execution identity. Start with the [Student application](getting-started.md). The exercise scopes services; it leaves Student data shared until you configure repository isolation.

## Enable tenancy

`Schemata.Application.Complex.Targets` includes `Schemata.Tenancy.Foundation`. In a manually composed host, add the package explicitly:

```shell
dotnet add package --prerelease Schemata.Tenancy.Foundation
```

Inside the existing `UseSchemata` callback, configure a request resolver and register the default tenant and host repositories alongside the Student repository:

```csharp
using Microsoft.AspNetCore.Builder;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Tenancy.Skeleton.Entities;

// Inside the UseSchemata callback.
schema.UseTenancy().UseHeaderResolver();
schema.ConfigureServices(services => {
    services.AddRepository<SchemataTenant, EfCoreRepository<AppDbContext, SchemataTenant>>();
    services.AddRepository<SchemataTenantHost, EfCoreRepository<AppDbContext, SchemataTenantHost>>();
});
```

Add the sets to `AppDbContext` and update the database schema. For the local SQLite exercise, start with a new database so the existing `EnsureCreatedAsync` call creates all three tables. For an existing database, use migrations instead.

```csharp
using Microsoft.EntityFrameworkCore;
using Schemata.Tenancy.Skeleton.Entities;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Student> Students => Set<Student>();
    public DbSet<SchemataTenant> Tenants => Set<SchemataTenant>();
    public DbSet<SchemataTenantHost> TenantHosts => Set<SchemataTenantHost>();
}
```

The header resolver accepts one nonempty tenant GUID in `x-tenant-id`. Without a resolver result, the request uses host scope. Tenant selection is not authorization; protect endpoints and verify the caller may use the selected tenant in a deployed application.

## Seed the catalog and expose a local probe

After the schema is ready and before `app.Run()`, seed a tenant through the manager and add this development endpoint:

```csharp
using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;

var tenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
await using (var scope = app.Services.CreateAsyncScope())
{
    var manager = scope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
    if (await manager.FindByTenantId(tenantId, default) is null)
    {
        await manager.CreateAsync(new SchemataTenant {
            Uid = tenantId,
            Name = "acme",
            DisplayName = "Acme",
        }, default);
    }
}

app.MapGet("/tenant-check", async (HttpContext http) => {
    var identity = http.RequestServices.GetRequiredService<TenantIdentity>();
    await http.Response.WriteAsync(identity.Uid?.ToString("D") ?? "host");
});
```

Resolve `TenantIdentity` from the final request provider. A service constructed by host DI does not acquire the current tenant's constructor dependencies just because it was requested from a tenant provider.

## Verify

Start the app and substitute its actual listening address:

```http
GET /tenant-check
x-tenant-id: 00000000-0000-0000-0000-000000000001
```

Expect the probe to return the seeded GUID. The same request without the header returns `host`; a malformed or unknown GUID fails tenant resolution. Remove the probe when finished.

## Next steps

- Add [tenant overrides and multiple resolvers](../cookbook/multi-tenant-cookbook.md).
- Configure [repository isolation](../documents/tenancy.md#repository-isolation) before using shared tables for private tenant data.
- Enable [tenant messaging](../documents/tenancy.md#messaging-bridge) if work crosses execution scopes.

## See also

- [Tenancy reference](../documents/tenancy.md)
- [Security](../documents/security.md)
