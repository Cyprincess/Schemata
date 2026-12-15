# Multi-tenant setup

## What you'll build

Select a tenant from a request header or a route parameter, require the two to agree when both are present, and resolve a tenant-specific service. Then carry that identity across a message execution scope.

## Prerequisites

- A working [multi-tenancy guide](../guides/multi-tenancy.md) app with the seeded Acme GUID and a host fallback.
- `Schemata.Tenancy.Messaging` for the message-scope step.

## Step 1: Combine the resolvers

Extend your existing tenancy registration inside the `UseSchemata` callback:

```csharp
using Microsoft.AspNetCore.Builder;

var tenancy = schema.UseTenancy()
                    .UseHeaderResolver()
                    .UsePathResolver()
                    .UseMessaging();
```

`UsePathResolver()` reads the `{Tenant}` route parameter as a GUID, not a catalog name or slug. Requests with either signal can select the tenant; two nonempty signals must select the same GUID. To include the authenticated `Tenant` claim as another agreement check, also call `UsePrincipalResolver()` and configure authentication. A principal can select a tenant when the request resolvers found none, but cannot override a different selected tenant.

## Step 2: Register a tenant-specific dependency

Add these declarations to an application file:

```csharp
public interface IFeatureGate
{
    bool ReportsEnabled { get; }
}

public sealed class DefaultFeatureGate : IFeatureGate
{
    public bool ReportsEnabled => false;
}

public sealed class AcmeFeatureGate : IFeatureGate
{
    public bool ReportsEnabled => true;
}
```

In the same callback as Step 1, register the fallback with host DI and the override with the tenant container:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

const string acme = "00000000-0000-0000-0000-000000000001";
tenancy.ForAll(services => services.AddSingleton<IFeatureGate, DefaultFeatureGate>())
       .ForTenant(acme, services => services.AddSingleton<IFeatureGate, AcmeFeatureGate>());
```

Services that consume the tenant-specific gate through constructor injection must themselves be activated in the tenant scope. A host singleton keeps the host dependencies it was constructed with.

## Step 3: Read the gate and verify message scope

Replace the guide's local probe with these two routes, after building the app and before `app.Run()`. The handler captures the final request provider and checks which identity is bound in a new message scope.

```csharp
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Messaging.Skeleton;
using Schemata.Tenancy.Skeleton.Tenancy;

RequestDelegate probe = Probe;
app.MapGet("/tenant-check", probe);
app.MapGet("/{Tenant}/tenant-check", probe);

static async Task Probe(HttpContext http)
{
    var invocation = http.RequestServices;
    var gate = invocation.GetRequiredService<IFeatureGate>();
    var runner = invocation.GetRequiredService<IMessageExecutionScopeRunner>();
    var captured = MessageContexts.Capture(invocation);
    var restored = await runner.RunAsync(captured,
        (services, _) => ValueTask.FromResult(services.GetRequiredService<TenantIdentity>()),
        http.RequestAborted);
    await http.Response.WriteAsync($"{restored.Uid?.ToString("D") ?? "host"}:{gate.ReportsEnabled}");
}
```

## Step 4: Verify resolver agreement and fallback

Send this request using the tenant GUID in both places:

```http
GET /00000000-0000-0000-0000-000000000001/tenant-check
x-tenant-id: 00000000-0000-0000-0000-000000000001
```

Expect the Acme GUID followed by `:True`. Omit the header and expect the same response. Change the header to a different valid GUID and expect tenant-resolution failure. Request `/tenant-check` without a header and expect `host:False`. Remove these development probes from deployed hosts.

## Step 5: Protect tenant continuation tokens (optional)

For an application that already issues protected continuation tokens, ensure the host has a registered `IDataProtectionProvider`, then add a profile in the tenancy callback:

```csharp
using Microsoft.AspNetCore.Builder;

tenancy.UseState(state => state.CookiePrefix = $"t.{state.TenantUid:N}.");
```

Register the token-producing execution graph inside the tenant provider. Follow the [tenant execution graph](../documents/tenancy.md#tenant-execution-graphs) for Insight or Report, including the Resource graph for mapped Report methods. Verify that a continuation issued for Acme resumes in Acme but is rejected under another tenant. This step changes the protection boundary, not the authorization policy or token format.

## Common pitfalls

- **Treating a tenant signal as credentials.** Header, path and query values select scope. Use authentication and authorization separately.
- **Expecting an override to rewrite the host service graph.** Host registrations still construct their own dependencies. Register the closed consumer and its tenant-specific dependencies in the tenant collection when required.
- **Confusing scoped services with isolated data.** Use [shared-table or database-per-tenant repositories](../documents/tenancy.md#repository-isolation) for tenant data. This recipe only isolates service resolution and message execution identity.

## See also

- [Multi-tenancy guide](../guides/multi-tenancy.md)
- [Tenancy reference](../documents/tenancy.md)
- [Message execution scopes](../documents/messaging/overview.md#scoped-execution)
