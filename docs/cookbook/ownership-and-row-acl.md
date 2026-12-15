# Stamp and filter rows by owner

## What you'll build

Add repository-level ownership to Student rows. The add advisor stamps new rows with the current user's canonical name, and the query advisor filters rows by that owner. Keep Resource operation permissions separate from repository ownership.

## Prerequisites

- The Student app from [Getting Started](../guides/getting-started.md), with its existing Student name advisor and SQLite repository.
- The authentication and permission setup from [Access control](../guides/access-control.md), if exposing ownership over HTTP. Use two permitted test users to check isolation. The code was traced against those host and repository paths; the steps were not executed.

## Step 1: Add the owner field

Add `IOwnable` from `Schemata.Abstractions.Entities` to the existing `Student` interface list. Keep its primary key, canonical name pattern, and other fields. Add this property to the class:

```csharp
public string? Owner { get; set; }
```

Apply the schema change before startup. For a disposable sample database, recreate it using the context initialization in Getting Started. A canonical owner looks like `users/<leaf-id>`; the application chooses the underlying user names. Standard Resource Create clears a client-supplied `Owner` before mapping.

## Step 2: Resolve the current canonical owner

The Identity principal factory replaces the user ID claim with the user's canonical name and configures the claim type as `IdentityClaims.Subject`. Use that value unchanged. For a host with an external identity provider, resolve its subject to your canonical user name rather than prefixing an arbitrary claim with `users/`.

```csharp
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Schemata.Entity.Repository;
using static Schemata.Abstractions.SchemataConstants;

public sealed class HttpContextOwnerResolver<TEntity>(IHttpContextAccessor http)
    : IOwnerResolver<TEntity>
{
    public ValueTask<string?> ResolveAsync(CancellationToken ct)
    {
        var principal = http.HttpContext?.User;
        var owner = principal?.Identity?.IsAuthenticated == true
            ? principal.FindFirstValue(IdentityClaims.Subject)
            : null;
        return ValueTask.FromResult(owner);
    }
}
```

## Step 3: Activate ownership on the repository

Add the services inside the existing `UseSchemata` callback. Replace the previous Student repository registration, retaining its name advisor and other configuration:

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;

schema.ConfigureServices(services => {
    services.AddHttpContextAccessor();
    services.TryAddScoped(typeof(IOwnerResolver<>), typeof(HttpContextOwnerResolver<>));

    services.AddRepository<Student, EfCoreRepository<AppDbContext, Student>>()
            .UseEntityFrameworkCore<AppDbContext>(
                (_, options) => options.UseSqlite("Data Source=app.db"))
            .UseOwner();
});
```

`UseOwner()` installs open-generic add and query advisors. They resolve `IOwnerResolver<TEntity>` and act on `IOwnable` entities. Supply a resolver that makes sense in each execution context; a background job has no HTTP principal. See [Repository ownership](../documents/repository/ownership.md) for the registration scope and advisor order.

## Step 4: Verify the owner filter

Obtain bearer tokens for Alice and Bob following [Identity](../guides/identity.md), with `student.create` and `student.list` granted to each. Replace the token values and run these requests against the sample app:

```shell
ALICE_TOKEN='paste-alices-access-token-here'
BOB_TOKEN='paste-bobs-access-token-here'

curl -i http://localhost:5000/v1/students \
     -H "Authorization: Bearer $ALICE_TOKEN" \
     -H 'Content-Type: application/json' \
     -d '{"full_name":"Alicia","age":22}'

curl -i http://localhost:5000/v1/students -H "Authorization: Bearer $ALICE_TOKEN"
curl -i http://localhost:5000/v1/students -H "Authorization: Bearer $BOB_TOKEN"
```

Alice should see Alicia's row; Bob should not. Run an equivalent cross-owner check for any other exposed lookup or mutation. A no-token call on a protected Resource route can fail authentication before the owner resolver runs.

## Step 5: Select how the repository handles an absent owner

`OnNullOwnerPolicy.Reject` is the default. An empty resolver result raises `PermissionDeniedException` during add or query. To configure a repository that must return no rows for an absent owner:

```csharp
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;

// Inside UseSchemata:
schema.ConfigureServices(services =>
    services.Configure<SchemataOwnerOptions>(options =>
        options.OnNullOwner = OnNullOwnerPolicy.EmptyResult));
```

`EmptyResult` supplies an empty query and blocks inserts that need an owner; a blocked insert writes no row. `AllowAll` removes the query filter and permits an unstamped add when the resolver returns no value. Use it only behind a separate policy that authorizes unscoped work.

## Step 6: Scope an administrative bypass

Authorize the administrator before calling the repository. This method passes the bypass only to its own query:

```csharp
using System.Collections.Generic;
using System.Threading;
using Schemata.Entity.Repository;

public sealed class AdminStudentService(IRepository<Student> repository)
{
    public IAsyncEnumerable<Student> ListAllAsync(CancellationToken ct) =>
        repository.ListAsync<Student>(null, ct, new QueryOptions(IgnoreOwner: true));
}
```

The bypass skips the query advisor; it does not grant permissions or change add stamping. A normal List query still uses the resolver. On a trusted direct add, an already-populated `Owner` is preserved.

## Common pitfalls

- **Missing resolver.** The open-generic advisors resolve `IOwnerResolver<TEntity>` when constructed, even if their entity-type check later skips the operation.
- **Only List is filtered.** A Resource `ListRequest` entitlement is specific to List. Repository ownership applies when the repository builds a query through the owner advisor; raw provider queries and explicit bypasses are outside it.
- **Direct untrusted writes.** The repository preserves an existing `Owner`. Keep untrusted input behind the Resource request boundary or clear that field before a direct add.

## See also

- [Repository ownership](../documents/repository/ownership.md)
- [Security](../documents/security.md)
- [Entity traits](../documents/entity/traits.md)
