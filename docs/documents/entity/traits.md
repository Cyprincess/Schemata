# Entity traits

Traits declare entity properties for persistence, repository advisors or subsystem code.
`AddRepository` wires default advisors for matching traits. Ownership adds `UseOwner()` and
an application resolver; resource naming still requires an application-supplied `Name`.

## Where the code lives

| Item | Path |
| --- | --- |
| Trait contracts | `src/Schemata.Abstractions/Entities/` |
| Built-in trait advisors | `src/Schemata.Entity.Repository/Advisors/` |
| EF Core JSON conversions | `src/Schemata.Entity.EntityFrameworkCore/SchemataModelCustomizer.cs` |
| LinqToDB property and column mapping | `src/Schemata.Entity.LinqToDB/SystemComponentModelDataAnnotationsSchemaAttributeReader.cs` |

## Trait-to-advisor summary

| Trait              | Built-in advisor                      | Pipeline   | Order            |
| ------------------ | ------------------------------------- | ---------- | ---------------- |
| `IIdentifier`      | `AdviceAddIdentifier<TEntity>`        | Add        | 90,000,000       |
| `ITimestamp`       | `AdviceAddTimestamp<TEntity>`         | Add        | 100,000,000      |
| `ITimestamp`       | `AdviceUpdateTimestamp<TEntity>`      | Update     | 100,000,000      |
| `IConcurrency`     | `AdviceAddConcurrency<TEntity>`       | Add        | 110,000,000 |
| `ICanonicalName`   | `AdviceAddCanonicalName<TEntity>`     | Add        | 120,000,000 |
| `ISoftDelete`      | `AdviceBuildQuerySoftDelete<TEntity>` | BuildQuery | 100,000,000 |
| `ISoftDelete`      | `AdviceAddSoftDelete<TEntity>`        | Add        | 900,000,000 |
| `ISoftDelete`      | `AdviceRemoveSoftDelete<TEntity>`     | Remove     | 900,000,000 |
| `IOwnable`         | `AdviceAddOwner<TEntity>`             | Add        | 121,000,000 |
| `IOwnable`         | `AdviceBuildQueryOwner<TEntity>`      | BuildQuery | 110,000,000 |
| `IExpiration`      | —                                     | —          | —           |
| `IDescriptive`     | —                                     | —          | —           |
| `IAnnotatable`     | —                                     | —          | —           |
| `IStateful`        | —                                     | —          | —           |
| `ITransition`      | —                                     | —          | —           |
| `ISourceReference` | —                                     | —          | —           |

Traits with no built-in advisor are data contracts: application code or other subsystems read and
write their properties. `IConcurrency` enforcement on update is provider-level, not an advisor — see
the `IConcurrency` section.

## IIdentifier

```csharp
public interface IIdentifier
{
    Guid Uid { get; set; }
}
```

Provides a `Guid` primary key. `RepositoryBase.ResolveKeyProperties` falls back to `Uid` when no
class-level `[PrimaryKey]` attribute resolves. `[PrimaryKey]` and the repeatable `[Index]` are
Schemata's own attributes in `Schemata.Abstractions.Entities` (class-level; `Properties` carries the
property names, `Index` adds `IsUnique`) — see
[overview.md](overview.md#primary-key-convention). The built-in `AdviceAddIdentifier` assigns a
fresh `Uid` whenever the property is still empty (`Guid.Empty`); an application that always sets a
specific `Uid` before `AddAsync` is not overridden.

## ITimestamp

```csharp
public interface ITimestamp
{
    DateTime? CreateTime { get; set; }
    DateTime? UpdateTime { get; set; }
}
```

Stores creation and last-update times. Public DTOs determine whether to expose these values.

| Advisor                          | Pipeline | Order       | Behavior                                                                                                                   |
| -------------------------------- | -------- | ----------- | -------------------------------------------------------------------------------------------------------------------------- |
| `AdviceAddTimestamp<TEntity>`    | Add      | 100,000,000 | Sets `CreateTime` and `UpdateTime` to one reading of the injected `TimeProvider`'s UTC clock, so both are equal on create. |
| `AdviceUpdateTimestamp<TEntity>` | Update   | 100,000,000 | Sets `UpdateTime` to the current UTC time.                                                                                 |

Both advisors run on every add and update of an `ITimestamp` entity; neither reads a per-call
override.

## IConcurrency

```csharp
public interface IConcurrency
{
    Guid Timestamp { get; set; }
}
```

Supports storage-level optimistic concurrency through a GUID version token. `Guid.Empty` denotes
an unstamped entity. For the separate public ETag contract, see
[resource interactions](../resource/aip-interactions.md).

| Advisor                         | Pipeline | Order       | Behavior                                        |
| ------------------------------- | -------- | ----------- | ----------------------------------------------- |
| `AdviceAddConcurrency<TEntity>` | Add      | 110,000,000 | Mints a new GUID and assigns it to `Timestamp`. |

There is no add-side suppress flag and no update advisor. The update check is enforced by the database,
gated on the concrete entity annotating its `Timestamp` with `[ConcurrencyCheck]`
(`System.ComponentModel.DataAnnotations`). The attribute on the interface does not flow to the
implementation, so each consuming entity declares it:

```csharp
[ConcurrencyCheck]
public Guid Timestamp { get; set; }
```

- **EF Core** reads `[ConcurrencyCheck]` natively. `UpdateAsync` keeps the tracked instance and
  records the caller-supplied `Timestamp` as the original value; the unit of work mints the next
  stamp immediately before `SaveChangesAsync`, which then issues
  `UPDATE ... WHERE <key> AND Timestamp = @original`. A zero-row result raises
  `DbUpdateConcurrencyException`, normalized to `AbortedException`. When the save fails, the
  caller-visible stamp is restored to its pre-rotation value.
- **LinqToDB** maps `[ConcurrencyCheck]` to an optimistic-lock column with
  `VersionBehavior.Guid`, and `UpdateAsync` calls `UpdateOptimisticWithRefreshAsync`: the guarded
  update rotates the stamp and refreshes the caller's instance. A zero-row result raises
  `AbortedException`.

Without `[ConcurrencyCheck]`, the update writes unconditionally; concurrent writers can lose updates.
The add stamp alone does not guard the update path.

## ICanonicalName

```csharp
public interface ICanonicalName
{
    string? Name          { get; set; }
    string? CanonicalName { get; set; }
}
```

Provides the resource identifier segment (`Name`) and API-relative canonical path
(`CanonicalName`), as in `publishers/acme/books/les-miserables`. The wire `name` field uses the
canonical path; see [resource naming](../resource/resource-naming.md).
Declare the pattern on the entity class:

```csharp
[CanonicalName("publishers/{publisher}/books/{book}")]
public class Book : ICanonicalName { /* ... */ }
```

| Advisor                           | Pipeline | Order       | Behavior                                                                                                                                |
| --------------------------------- | -------- | ----------- | --------------------------------------------------------------------------------------------------------------------------------------- |
| `AdviceAddCanonicalName<TEntity>` | Add      | 120,000,000 | Resolves the `[CanonicalName]` pattern against entity properties via `ResourceNameDescriptor` and writes the result to `CanonicalName`. |

The advisor has no suppress flag and runs whenever the entity implements `ICanonicalName` and its type
carries a registered pattern.

The consuming application owns `Name`. It may supply an explicit value before creation or register
an `IRepositoryAddAdvisor<TEntity>` that assigns missing names before
`AdviceAddCanonicalName.DefaultOrder` (120,000,000). The framework does not generate a fallback
`Name`. Its generated `Uid` is a separate persistence identifier.

For an addressable `ICanonicalName` pattern, the final placeholder binds to `Name` regardless of its
spelling. `ResourceNameDescriptor.Resolve` rejects missing, empty, or whitespace-only segment values
with `ValidationException`; a prefilled `CanonicalName` does not substitute for `Name`. These rules
also apply to framework-created persisted resources. BPMN graph node and graph reference names are
internal graph identifiers, not an exemption for persisted Flow runtime rows.

See [consumer-owned resource names](../repository/mutation-pipeline.md#consumer-owned-resource-names)
for an advisor implementation and open-generic or entity-specific registration. The implementation
is in `src/Schemata.Entity.Repository/Advisors/AdviceAddCanonicalName.cs` and
`src/Schemata.Common/ResourceNameDescriptor.cs`.

## ISoftDelete

```csharp
public interface ISoftDelete
{
    DateTime? DeleteTime { get; set; }
    DateTime? PurgeTime  { get; set; }
}
```

Soft deletion sets `DeleteTime` instead of removing the row. `PurgeTime` records an optional
retention deadline; the application owns its enforcement.

| Advisor                               | Pipeline   | Order       | Behavior                                                                                                                                             |
| ------------------------------------- | ---------- | ----------- | ---------------------------------------------------------------------------------------------------------------------------------------------------- |
| `AdviceBuildQuerySoftDelete<TEntity>` | BuildQuery | 100,000,000 | Appends `.Where(e => e.DeleteTime == null)` to every query.                                                                                          |
| `AdviceAddSoftDelete<TEntity>`        | Add        | 900,000,000 | Clears `DeleteTime` to `null` so a newly added entity is never marked deleted.                                                                       |
| `AdviceRemoveSoftDelete<TEntity>` | Remove | 900,000,000 | Sets `DeleteTime`, calls update with the same mutation options, and returns `Handle` to prevent a physical delete. |

The add and remove advisors skip when the call passes `MutationOptions.IgnoreSoftDelete`. The query
filter skips separately under `QueryOptions.IgnoreSoftDelete`.

## IOwnable

```csharp
public interface IOwnable
{
    string? Owner { get; set; }
}
```

Records the canonical name of the principal that owns the entity (e.g., `users/chino`). These
advisors ship in `Schemata.Entity.Repository` and are all registered by `UseOwner()`:

| Advisor                                               | Pipeline     | Order       | Behavior                                                                                                        |
| ----------------------------------------------------- | ------------ | ----------- | --------------------------------------------------------------------------------------------------------------- |
| `AdviceAddOwner<TEntity>`                             | Add          | 121,000,000 | Calls `IOwnerResolver<TEntity>.ResolveAsync` and assigns `Owner` when it is unset.                              |
| `AdviceBuildQueryOwner<TEntity>`                      | BuildQuery   | 110,000,000 | Appends `.Where(e => e.Owner == owner)` to every query.                                                         |

`[ResourceReference]` is declarative metadata for cross-resource canonical-name associations;
the framework performs no write-time reference validation. It is not an ownership capability.

`AdviceAddOwner` and `AdviceBuildQueryOwner` consult `SchemataOwnerOptions.OnNullOwner` when the
resolver returns null or an empty string: `Reject` (default) throws `PermissionDeniedException`, `EmptyResult` blocks,
`AllowAll` continues.

## IExpiration

```csharp
public interface IExpiration
{
    DateTime? ExpireTime { get; set; }
}
```

Stores a deadline chosen by application code. The trait does not schedule expiry or delete rows.

## IDescriptive

```csharp
using System.Collections.Generic;

public interface IDescriptive
{
    string?                      DisplayName  { get; set; }
    Dictionary<string, string?>? DisplayNames { get; set; }
    string?                      Description  { get; set; }
    Dictionary<string, string?>? Descriptions { get; set; }
}
```

`DisplayName` and `Description` carry unlocalized labels. The two maps hold localized variants
with keys such as `"en"` and `"zh-Hans"`. The trait declares storage and does not validate label
length, uniqueness or locale keys.

Declaration-site labels feed the same four members. Stock `[DisplayName]` and `[Description]` from
`System.ComponentModel` supply the unlocalized pair; the repeatable
`[Localized(locale, displayName, description?)]` in `Schemata.Abstractions.Entities` supplies the
maps, one entry per language tag.

```csharp
using System.ComponentModel;
using Schemata.Abstractions.Entities;

[DisplayName("Approval")]
[Description("Routes a request to an approver.")]
[Localized("zh-Hans", "审批", "将请求路由给审批人。")]
[Localized("ja", "承認", "リクエストを承認者に回します。")]
public UserTask Approval { get; set; } = new();
```

`DescriptiveExtensions.ApplyLabels(MemberInfo, IDescriptive)` in `Schemata.Common` reads those
attributes onto a target. Whatever the target already holds wins: the unlocalized pair is assigned
only when it is null, and each localized entry goes in through `TryAdd`, so a language tag already on
the target keeps its value. `Label(displayName, description?)` and
`Localize(locale, displayName, description?)` write from code and replace what the target holds.
`CopyLabels(source, target)` moves all four members and hands the target the source's own
`DisplayNames` / `Descriptions` instances, so a later `Localize` on either side shows up on both.

## IAnnotatable

```csharp
using System.Collections.Generic;

public interface IAnnotatable
{
    Dictionary<string, string?> Annotations { get; set; }
}
```

Declares an application annotations map. The built-in provider conventions map eligible
dictionaries to JSON. An application that exposes annotations owns allowed keys and size
validation; the trait does not enforce them.

## IStateful

```csharp
public interface IStateful
{
    string? State { get; set; }
}
```

Declares a string-valued state for application or subsystem logic. The repository adds no state
machine or enum contract.

## ITransition

```csharp
public interface ITransition
{
    string  Event     { get; set; }
    string? Note      { get; set; }
    string? UpdatedBy { get; set; }
}
```

Records an audit event: `Event` is the event-type identifier (e.g., `created`, `updated`), `Note` an
optional human-readable note, `UpdatedBy` the canonical name of the principal who triggered it. Pair
with `ITimestamp` for a complete audit record. No built-in advisor.

## ISourceReference

```csharp
using System;

public interface ISourceReference
{
    string? SourceType      { get; set; }
    string? Source          { get; set; }
    Guid?   SourceTimestamp { get; set; }
}
```

A weak-consistency reference from a derived row (event, audit entry) back to its originating entity:
`SourceType` is the source CLR `Type.FullName`, `Source` its `ICanonicalName.CanonicalName`, and
`SourceTimestamp` a snapshot of its `IConcurrency.Timestamp` at capture time. All three are nullable so
rows with no semantic source leave them empty. No built-in repository advisor.

## Common combinations

| Pattern          | Traits                                       |
| ---------------- | -------------------------------------------- |
| Basic entity     | `IIdentifier` + `ITimestamp` + `ISoftDelete` |
| Concurrency-safe | adds `IConcurrency`                          |
| Named resource   | adds `ICanonicalName`                        |
| Owned resource   | adds `IOwnable`                              |
| Audited resource | adds `ITransition`                           |

## JSON columns and declared conversions

Scalar dictionaries (`Dictionary<string, T>` with scalar values) and scalar collections (`List<T>`/arrays of scalar values) map automatically to a provider JSON column on both the EF Core and LINQ to DB bridges. The automatic eligibility set is fixed; it does not expand for nested shapes such as `Dictionary<string, List<string>>`.

A member outside that set still persists when it declares the column explicitly:

```csharp
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;

[Column(TypeName = "TEXT")]
public Dictionary<string, List<string>>? Map { get; set; }
```

The declared member uses the framework JSON converter unless the application already supplied a
member-level `LinqToDB.Mapping.ValueConverterAttribute` or an EF Core `HasConversion` before the
Schemata conventions run. Malformed stored JSON fails on read. `[NotMapped]` keeps a member out of
the mapping. A `MappingSchema.SetConverter<T, string>` registration alone does not declare a column;
add a `[Column]` declaration or a member-level converter.

## See also

- [Entity overview](overview.md)
- [Mutation pipeline](../repository/mutation-pipeline.md)
- [Query pipeline](../repository/query-pipeline.md)
- [Public resource fields](../resource/aip-modeling.md#requirement-matrix)
