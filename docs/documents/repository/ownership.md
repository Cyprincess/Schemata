# Repository ownership

`UseOwner()` enables owner assignment and owner-scoped reads for `IOwnable` entities.
The operation resolves ownership through the application's `IOwnerResolver<TEntity>`.

## Where the code lives

| Item                                              | Path                                                                                       |
| ------------------------------------------------- | ------------------------------------------------------------------------------------------ |
| `IOwnerResolver<TEntity>`                         | `src/Schemata.Entity.Repository/IOwnerResolver.cs`                                         |
| `SchemataOwnerOptions`                            | `src/Schemata.Entity.Repository/SchemataOwnerOptions.cs`                                   |
| `AdviceAddOwner<TEntity>`                         | `src/Schemata.Entity.Repository/Advisors/AdviceAddOwner.cs`                                |
| `AdviceBuildQueryOwner<TEntity>`                  | `src/Schemata.Entity.Repository/Advisors/AdviceBuildQueryOwner.cs`                         |
| `UseOwner` extension                              | `src/Schemata.Entity.Repository/Extensions/SchemataRepositoryBuilderOwnerExtensions.cs`    |

## IOwnerResolver

```csharp
public interface IOwnerResolver<TEntity>
{
    ValueTask<string?> ResolveAsync(CancellationToken ct);
}
```

`IOwnerResolver<TEntity>` resolves the owner name for entities of type `TEntity` in the current
request. Applications can register different strategies for different entity types.

## Advisors

### AdviceAddOwner

`AdviceAddOwner<TEntity>` implements `IRepositoryAddAdvisor<TEntity>`. It runs during the add mutation pipeline and populates `IOwnable.Owner`.

**Order:** `AdviceAddCanonicalName.DefaultOrder + 1_000_000` = 121,000,000. Runs after `AdviceAddCanonicalName` so the entity's own canonical name is settled before the owner is assigned.

**Behavior:**

1. If the entity does not implement `IOwnable`, skips.
2. If `IOwnable.Owner` is already non-null/non-empty, skips — callers can override the default by pre-setting the owner.
3. Calls `IOwnerResolver<TEntity>.ResolveAsync`. If the result is non-empty, assigns it to `IOwnable.Owner` and returns `Continue`.
4. When the resolver returns null or an empty string, the advisor applies `SchemataOwnerOptions.OnNullOwner`:
   - `Reject` (default) — throws `PermissionDeniedException`.
   - `EmptyResult` — returns `Block`.
   - `AllowAll` — returns `Continue`.

### AdviceBuildQueryOwner

`AdviceBuildQueryOwner<TEntity>` implements `IRepositoryBuildQueryAdvisor<TEntity>`. It applies a global query filter restricting results to entities owned by the current caller.

**Order:** `AdviceBuildQuerySoftDelete.DefaultOrder + 10_000_000` = 110,000,000.

**Behavior:**

1. If the query passes `QueryOptions.IgnoreOwner`, skips.
2. If `TEntity` does not implement `IOwnable`, skips.
3. Calls `IOwnerResolver<TEntity>.ResolveAsync`. If non-empty, appends `.OfType<IOwnable>().Where(e => e.Owner == owner).OfType<TEntity>()`.
4. When the resolver returns null or an empty string, it applies the same policy as `AdviceAddOwner`.

## Registration

```csharp
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.EntityFrameworkCore;

services.AddRepository<Student, EfCoreRepository<AppDbContext, Student>>()
        .UseOwner();
```

`UseOwner()` registers `SchemataOwnerOptions`, `AdviceBuildQueryOwner<>` and `AdviceAddOwner<>`. Registrations use `TryAddEnumerable`. Reference validation is application-owned: `[ResourceReference]` is declarative metadata and the framework performs no write-time type or existence checks.

Register a concrete `IOwnerResolver<TEntity>` to scope ordinary operations. When neither resolver supplies an owner, `OnNullOwner` applies. A typical implementation reads the current principal from `IHttpContextAccessor`:

```csharp
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;

services.AddHttpContextAccessor();
services.AddScoped(typeof(IOwnerResolver<>), typeof(PrincipalOwnerResolver<>));
```

```csharp
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Schemata.Entity.Repository;

public sealed class PrincipalOwnerResolver<TEntity> : IOwnerResolver<TEntity>
    where TEntity : class
{
    private readonly IHttpContextAccessor _accessor;

    public PrincipalOwnerResolver(IHttpContextAccessor accessor) { _accessor = accessor; }

    public ValueTask<string?> ResolveAsync(CancellationToken ct)
    {
        var owner = _accessor.HttpContext?.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        return new(owner);
    }
}
```

## Per-operation owner options

Ownership is controlled per call. A query that must include every owner passes
`QueryOptions(IgnoreOwner: true)`, and `AdviceBuildQueryOwner` skips the filter for that call only.
Insert stamping has no bypass: `AdviceAddOwner` assigns the owner only while `Owner` is unset, so
pre-assign the value the seed or import needs.

```csharp
using System.Linq;
using Schemata.Entity.Repository;

var all = await repository.ListAsync<Document>(
    null, ct, new QueryOptions(IgnoreOwner: true)).ToListAsync(ct);
```

Pass the option at the owner-free query's call site. Built-in resource reads retain their owner
filter. A request advisor querying a different repository does not change the handler's query
options.

## Override and bypass

`AdviceAddOwner` leaves an already-set `Owner` untouched, so a caller that pre-assigns ownership
keeps control. The advisor fires whether the entity reaches the repository through the resource
layer or directly.

## Extension points

- **Custom `OnNullOwner` policy**: configure `SchemataOwnerOptions.OnNullOwner` to `AllowAll` for background jobs that run without a principal.
- **Per-entity resolver**: register `IOwnerResolver<MyEntity>` with a closed-generic registration to override the open-generic fallback for a specific entity type.
- **Authorized operation owner**: the advisors consult a resolver keyed by `SchemataOwnerOptions.OperationResolverKey` before the unkeyed resolver. The [Push subscription manager](../push/subscriptions.md#ownership-and-projection) supplies the delegated owner through this key for the selected entity during management. The unkeyed resolver retains its role outside those operations.

## Design motivation

Ownership filtering is simple equality (`Owner == resolvedOwner`). It requires no custom LINQ expression and no per-entity provider. For complex access policies (role checks, attribute-based access, hierarchical ownership), use `IEntitlementProvider` from `Schemata.Security.Skeleton` instead.

## See also

- [entity/traits.md](../entity/traits.md) — `IOwnable` interface definition
- [query-pipeline.md](query-pipeline.md) — `AdviceBuildQueryOwner` in the build-query stage
- [mutation-pipeline.md](mutation-pipeline.md) — `AdviceAddOwner` in the add pipeline
