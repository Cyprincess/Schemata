# JSON serialization

`UseJsonSerializer()` configures the ambient, minimal-API and MVC JSON options. It installs
polymorphic serialization for registered derived types, including structured error details.
Resource HTTP transport adds member-name projections on top of those options.

## Where the code lives

| Concern | Source |
| --- | --- |
| Activation and base defaults | `src/Schemata.Core/Features/SchemataJsonSerializerFeature.cs`, `Extensions/ServiceCollectionExtensions.cs`, `Json/JsonStringNumberConverter.cs` |
| Polymorphism | `src/Schemata.Abstractions/Json/PolymorphicAttribute.cs`, `src/Schemata.Common/Json/PolymorphicTypeResolver.cs`, `src/Schemata.Common/AppDomainTypeCache.cs` |
| Resource aliases | `src/Schemata.Common/ResourceWireNameRules.cs`, `src/Schemata.Transport.Http/SchemataJsonTraits.cs`, `Extensions/ServiceCollectionExtensions.cs`, `src/Schemata.Transport.Grpc/Proto/SchemataProtoModelConfigurator.cs` |

## Base settings

`SchemataJsonSerializerFeature` consumes the optional `Action<JsonSerializerOptions>` from
`Configurators` and calls `AddSchemataJsonSerializer`. The registration configures
`IOptions<JsonSerializerOptions>`, `Microsoft.AspNetCore.Http.Json.JsonOptions` and
`Microsoft.AspNetCore.Mvc.JsonOptions`, independently of whether MVC controllers are enabled.
Each receives the defaults, then the application's callback.

| Setting | Default and effect |
| --- | --- |
| `MaxDepth` | 32 levels |
| `PropertyNamingPolicy` | `SnakeCaseLower` for properties without an explicit wire name |
| `DictionaryKeyPolicy` | `SnakeCaseLower` on write; deserialized dictionary keys retain their spelling |
| `NumberHandling` | `AllowReadingFromString` |
| `DefaultIgnoreCondition` | `WhenWritingNull` |
| Enum converter | `JsonStringEnumConverter` with `KebabCaseLower` |
| Signed 64-bit integer converter | Read a JSON integer or parse an integer string; write the `long` value as a string |
| Type resolver | `PolymorphicTypeResolver.Instance` |

Distinct dictionary keys such as `FooBar` and `foo_bar` can write the same JSON member name.
Use stable keys, or make human-readable labels values when their spelling must survive a round
trip. The `long` converter lets clients preserve integers outside JavaScript's safe range. A
property-level converter can override this default for an owning protocol; the
[Authorization reference](../authorization.md) describes its protocol fields.

## Polymorphic serialization

Annotate a public derived class with `PolymorphicAttribute` and the base/interface it implements.
The application below can serialize an instance as an `IErrorDetail` entry with the specified
custom type URL, assuming the assembly is loaded before the resolver is initialized:

```csharp
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Json;

[Polymorphic(typeof(IErrorDetail), Name = "type.example.com/StudentIssue")]
public sealed class StudentIssue : IErrorDetail
{
    public string? Student { get; set; }
}
```

The resolver snapshots exported types indexed by `AppDomainTypeCache` on initialization and
adds discovered classes to the base type's `JsonPolymorphismOptions`. A specified `Name` becomes
the `@type` discriminator; omitting `Name` registers the runtime type without a discriminator.
Built-in error details declare their `type.googleapis.com/google.rpc.*` URL. For an interface
declared as the serialized type, the configured resolver selects the underlying registered
shape on write rather than writing only the interface's members. This applies through the
Core serializer feature even without the HTTP transport.

The resolver fails serialization of an unregistered derived type. It sets
`IgnoreUnrecognizedTypeDiscriminators` when reading; this does not make an interface itself
instantiable. Read more about the [type index](feature-system.md#metadata-publication) and
[gRPC detail projection](error-model.md#grpc-transport).

## SchemataJsonTraits

`SchemataTransportHttpFeature` depends on the Core serializer feature and post-configures the
three JSON option types. `SchemataJsonTraits` wraps the active resolver chain and changes
member contracts through `ResourceWireNameRules`. Ordinary JSON serialization with just
`UseJsonSerializer()` does not apply those resource aliases.

| CLR member | HTTP JSON | gRPC protobuf |
| --- | --- | --- |
| `ICanonicalName.Name` | Removed from the JSON contract | Skipped when the model adds fields |
| `ICanonicalName.CanonicalName` | `name` under the default naming policy | `name` for the generated field |
| `IFreshness.EntityTag` | `etag` under the default naming policy | `etag` for the generated field |
| `IEntitiesResult<TEntity,TItem>.Entities` | Resolved entity plural, then the active property naming policy | Resolved entity plural, underscored for the generated field |

The List name comes from `ResourceNameDescriptor.ForType(TEntity)`, independent of request,
detail and summary type names. gRPC uses `SchemataProtoModelConfigurator` when adding generated
fields and does not apply the HTTP JSON options. The gRPC configurator preserves members
already present in the model; application-defined protobuf mappings can differ.

| Naming requirement | HTTP | gRPC |
| --- | --- | --- |
| Resource name field ([AIP-122](https://google.aip.dev/122)) | **Enforced** as `name` for the standard trait projection. | **Enforced** as `name` for the generated trait field. |
| Freshness field name when present ([AIP-154](https://google.aip.dev/154)) | **Enforced** as `etag` for the standard trait projection. | **Enforced** as `etag` for the generated trait field. |
| List collection field named for the plural resource ([AIP-132](https://google.aip.dev/132)) | **Enforced** by the default result projection. | **Enforced** for the generated result field. |

These rows concern field naming only. See [AIP modeling](../resource/aip-modeling.md) and
[AIP interactions](../resource/aip-interactions.md) for requirements beyond serialization.

## Extension points

Pass a delegate to `UseJsonSerializer()` to change the base policy or register converters:

```csharp
using Microsoft.AspNetCore.Builder;

var builder = WebApplication.CreateBuilder(args);
builder.UseSchemata(schema => schema.UseJsonSerializer(options => options.WriteIndented = true));
```

This is a host configuration fragment. The callback runs separately for each configured
options instance; HTTP transport post-configuration runs after it.

## Caveats

- Load assemblies containing polymorphic types before the resolver singleton initializes.
  The underlying type index can refresh, but an already constructed resolver does not rescan.
- Replacing the resolver in the application's callback can bypass the built-in polymorphism.
  Preserve that resolver in your chain if responses still carry `IErrorDetail` values.

## See also

- [Error model](error-model.md) describes JSON detail payloads and their protobuf counterparts.
- [Feature system](feature-system.md) describes deferred configuration and phase ordering.
