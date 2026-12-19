# AIP resource modeling

Resource registration connects a persistence entity to its write, detail, and summary shapes. This reference compares their HTTP JSON and gRPC protobuf projections with the API Improvement Proposals (AIPs). See [AIP interactions](aip-interactions.md) for methods and wire binding, and [AIP business logic](aip-business-logic.md) for errors, policy, and asynchronous work.

## Where the code lives

| Source | Role |
| --- | --- |
| `src/Schemata.Abstractions/Resource/ResourceAttribute.cs` | Selects entity, request, detail, and summary types |
| `src/Schemata.Core/Building/ResourceRegistry.cs` | Claims patterns and collections; publishes registrations |
| `src/Schemata.Common/ResourceNameDescriptor.cs` | Resolves canonical identity, parent values, and routes |
| `src/Schemata.Resource.Foundation/ResourceOperationHandler.Create.cs` and `ResourceOperationHandler.Update.cs` | Apply request mappings while controlling parent and server-owned fields |
| `src/Schemata.Common/ResourceWireNameRules.cs` | Shares wire aliases across transports |
| `src/Schemata.Transport.Http/SchemataJsonTraits.cs` | Applies Resource JSON properties and names |
| `src/Schemata.Transport.Grpc/Proto/SchemataProtoModelConfigurator.cs` and `GrpcSchema.cs` | Configure protobuf fields and build reflection descriptors from the wire model |

## Model boundaries

| Role | Runtime use |
| --- | --- |
| Entity | Repository operations and identity pattern |
| Request | Create and Update input, mapped into the entity |
| Detail | Single-resource representation, mapped from the entity |
| Summary | List item, mapped from the entity |

All four roles implement `ICanonicalName`. The shortened `Use<...>()` overloads reuse the preceding type.
`[Resource<TEntity, TRequest>]` instead uses the entity for detail and summary; specify all four roles to make an
independent projection explicit. Design the public representation deliberately: if endpoints expose different
resource schemas, the static DTO split does not satisfy the same-schema requirement in [AIP-121](https://google.aip.dev/121#methods)
or implement the client-selected views and masks in [AIP-157](https://google.aip.dev/157).

### Identity, parents, and references

`[CanonicalName("publishers/{publisher}/books/{book}")]` supplies `Book`, `Books`, a collection route, and a canonical parent pattern. The host supplies the internal leaf `Name`, usually through a repository add advisor. The framework derives `CanonicalName`, and both adapters expose it as `name` while suppressing the leaf field. `Uid` is independent: `AdviceAddIdentifier` fills an empty `Uid` with `Guid.NewGuid()`; a supplied nonempty UID on a direct repository add is retained. Standard resource writes clear the input UID. An output DTO that includes the UID exposes it as a string on each wire. See [Resource naming](resource-naming.md) and [consumer-owned resource names](../repository/mutation-pipeline.md#consumer-owned-resource-names).

HTTP Create sets the DTO's structural parent properties and `IChild.Parent` from the route when available. gRPC Create dispatches the request message without URI values; an `IChild` write DTO carries the canonical parent as a string. `AdviceApplyChildParent.Apply` validates a supplied child-parent path and applies it to the entity. An unannotated structural parent property holds a segment ID; a structural property marked `[ResourceReference]` holds the canonical path through its segment. Existing-row Update keeps the parent from the addressed row across mapping; the allow-missing branch derives parent values from the target name when it creates a row. See [create](create-pipeline.md) and [update](update-pipeline.md).

Use `[ResourceReference]` on canonical-name associations. Its optional target type is metadata, not a write-time check of target type or existence. A structural parent reference can be checked for the shape required to compose the child's name; that check does not look up the parent. The attribute creates no foreign key or cascade. Applications own referential integrity and authorization.

### Wire projection

Both adapters use the resource entity's descriptor for the plural list field and use `name` and `etag` as trait aliases. HTTP applies the configured JSON naming, enum, and null policies. gRPC configures fields and supported dictionary maps with protobuf-net. Reflection derives from the same model: it includes enum declarations for CLR enums and uses proto2 schema generation, with a descriptor option for `request_id` on recognized request-identity DTOs. Optional field labels in this schema do not establish a proto3 `optional` contract.

## Status vocabulary

| Status | Meaning |
| --- | --- |
| Enforced | The registered runtime generates or checks the stated requirement. |
| Extension point | The runtime supplies a specific hook; the application supplies behavior. |
| Application responsibility | The application must model or validate it. |
| Partial | The runtime implements some parts but leaves a stated gap. |
| Not implemented | The registered path has no dedicated contract. |
| Not applicable | The requirement concerns a construct outside this transport. |

## Requirement matrix

These statuses cover the stated requirement on a registered resource with the named adapter enabled. Registration, mapping, and the actual wire schema all affect the result.

| AIP and requirement | HTTP | gRPC | Evidence and limits |
| --- | --- | --- | --- |
| [121: resources and hierarchy](https://google.aip.dev/121). Prefer a resource hierarchy separate from storage; require acyclic containment and user-specified references. | Application responsibility | Application responsibility | The entity's canonical pattern declares one hierarchy. `ResourceAttribute` separates roles. The application chooses the nouns, hierarchy, and graph. |
| [121: methods and consistency](https://google.aip.dev/121#methods). Require Get, List except for singletons, a common resource schema across methods, and steady resource state at completion for management-plane operations. | Partial | Partial | `ResourceRegistration.Operations` can remove Get/List; independently selected payloads can diverge. The standard write handlers stage writes and commit; the application owns system-wide consistency, including external effects and read backends. |
| [122: name field](https://google.aip.dev/122#fields-representing-resource-names). Require a string `name` carrying the resource name. | Enforced | Enforced | `ResourceWireNameRules` maps `ICanonicalName.CanonicalName` to `name` and hides leaf `Name` on registered models. Application mapping or a custom output must still populate the value. |
| [122: uniqueness, syntax, and references](https://google.aip.dev/122). Names must be unique in the API; collections and IDs follow their respective syntax; reference fields carry resource-name strings. | Partial | Partial | `ResourceRegistry` rejects normalized pattern and collection conflicts. `ResourceNameDescriptor` checks shape and concrete segments; it does not enforce all AIP character, normalization, or naming rules. Applications supply resource names and own any persistence policy for application-specific keys. |
| [123: resource types and descriptors](https://google.aip.dev/123). Define a service-qualified type and conforming patterns; resource annotations are recommended. | Partial | Partial | One pattern supplies `Singular` and `Plural` via `ResourceNameDescriptor`. AIP name-style rules, multiple-pattern ordering, and `google.api.resource` metadata are not implemented by that descriptor. |
| [124: canonical parent and alternative associations](https://google.aip.dev/124). Require at most one canonical parent and never require two List parents. | Enforced | Enforced | Each `ResourceNameDescriptor` has one parent path, List has one parent selector, and existing-row Update preserves parent identity. The application models secondary associations and their filters. |
| [126: enum conventions](https://google.aip.dev/126). Enums are optional for stable vocabularies; follow naming, zero value, placement, and evolution rules. | Partial | Partial | Default HTTP output uses kebab-case enum values; the protobuf schema has enum declarations. Neither chooses the domain meaning of zero, verifies AIP value names, or enforces evolution policy. See `SchemataJsonSerializerFeature` and `GrpcSchema`. |
| [128: declarative-friendly resources](https://google.aip.dev/128). Use strongly consistent lifecycle methods and supply output-only `reconciling` when needed. | Not implemented | Not implemented | Resource registration has no declarative-friendly style or reconciler. Standard methods and DTO fields alone do not establish the required lifecycle. |
| [129: field ownership and effective values](https://google.aip.dev/129). Require one owner per field, preserve client-owned values, and model separately named effective values. | Partial | Partial | `ResourceSanitizePipelineAdvisor` clears known server fields on Create and Update and keeps the Update `etag` as a precondition. Define effective values and normalization in the application. Sanitization does not generate annotations. |
| [140: field names](https://google.aip.dev/140). Use lower_snake_case in proto definitions and proper plural forms for repeated fields. | Partial | Partial | Both code-first adapters apply snake_case by default, including entity-derived List names. AIP-140's casing rule is for proto definitions, not a mandate to use snake_case in JSON. Applications choose domain terms and check field spelling. |
| [141: quantities](https://google.aip.dev/141). Require a unit suffix for clear units of measure, prefer `_count` for item counts, and disallow unsigned integers. | Application responsibility | Application responsibility | Mapping and serialization project the declared numeric field without assigning its units, bounds, or suffix. |
| [142: time and duration](https://google.aip.dev/142). Prefer the common timestamp, duration, and civil-date types and the applicable field names. | Partial | Partial | Built-in timestamp advisors assign UTC values to `ITimestamp`. HTTP projects them as JSON date/time text; the Resource gRPC model uses the `Timestamp` representation for CLR `DateTime`. This does not supply semantic typing or naming for application durations and civil dates. |
| [143: standardized codes](https://google.aip.dev/143). Use the appropriate type and document the standard; prefer canonical output casing where applicable. | Application responsibility | Application responsibility | No resource advisor selects a code registry or validates a resource's generic string fields against it. |
| [144: repeated fields](https://google.aip.dev/144). Require plural names, prefer bounded collections, and disallow inline bodies of other resources. | Partial | Partial | List's collection alias comes from the registered entity, not the item DTO. Applications choose cardinality, public repeated fields, reference shape, and Add/Remove semantics. |
| [145: ranges](https://google.aip.dev/145). Prefer same-type endpoints with documented boundary semantics, or an interval type where appropriate. | Application responsibility | Application responsibility | The application chooses the field names, validates endpoint order, and documents whether endpoints are inclusive. |
| [146: generic fields](https://google.aip.dev/146). Prefer the least generic shape that serves the use case. | Application responsibility | Application responsibility | The adapters can project dictionaries. Resource registration does not choose a map, discriminated union, or other generic schema for an application. Verify null map entries separately on each transport. |
| [147: sensitive inputs](https://google.aip.dev/147). Prefer input-only secrets, with separate optional presence or obfuscated outputs where appropriate. | Extension point | Extension point | Separate request and response types let an application omit secrets. The application owns storage, authorization, and the presence or obfuscation contract; `ResourceAttribute` alone does not flag a sensitive value. |
| [148: standard fields](https://google.aip.dev/148). Use standard semantics for `name`, `parent`, display name, timestamps, annotations, IP addresses, and optional system UID. | Partial | Partial | Resource and repository traits cover some standard fields. The adapters emit string `uid` when the selected detail includes it; repository generation and request sanitization do not establish every AIP-148 annotation, validation, or semantic rule. |
| [149: unset primitive values](https://google.aip.dev/149). Use proto `optional` only when distinguishing unset from default is necessary. | Not applicable | Partial | HTTP has no proto `optional` declaration. Code-first configuration derives field presence from CLR and protobuf-net member settings; `GrpcSchema` uses proto2 and does not apply AIP-149's selective proto3 declaration rule. |
| [156: singletons](https://google.aip.dev/156). Always-existing parent-scoped resources require a static terminal segment, no ID, and no Create/Delete. | Not implemented | Not implemented | Resource Foundation requires an addressable terminal placeholder. Removing verbs from the operation whitelist does not establish a singleton lifecycle or static name. |
| [190: naming conventions](https://google.aip.dev/190). Prefer American-English definitions and `VerbNoun` method names. | Partial | Partial | HTTP uses the declared collection and custom verb; `GrpcResourceNaming` derives method names from the descriptor. The application owns English terminology, consistent method names, and public request and response message names. |
| [202: field format metadata](https://google.aip.dev/202#format). UUID4 describes UUID version 4 strings; [AIP-148](https://google.aip.dev/148#uid) calls for that annotation on exposed `uid` fields. | Not applicable | Not implemented | The Resource descriptor does not add the UUID4 option to `uid` or automatically to `request_id`. See [request identification](aip-interactions.md#create-update-and-delete) for the separate runtime format. |
| [213: common protobuf components](https://google.aip.dev/213#existing-global-common-components). Use approved global common components. | Not applicable | Enforced when a `google/api/*` dependency is emitted | This classification applies only to generated dependencies in the approved `google.api` package, not the descriptor as a whole. Generated `request_id` no longer introduces `google/api/field_info.proto` by itself. Publishing an organization-specific common proto package is outside Resource reflection. |
| [203: field behavior](https://google.aip.dev/203). Annotate request fields with their behaviors and ignore input to output-only fields and their mask paths. | Partial | Partial | Standard Create and Update sanitize built-in field names; the update path protects them during mapping. These rules do not apply to arbitrary custom fields, and the generated protobuf schema lacks general `google.api.field_behavior` annotations. |
| [214: expiration](https://google.aip.dev/214). Use an absolute timestamp; when relative expiration is supported, require an expiration `oneof` with input-only `ttl` and return the absolute time. | Partial | Partial | `IExpiration.ExpireTime` is a data slot. The Resource path does not implement the relative `ttl` contract or expire rows based on the timestamp. |
| [216: states and transitions](https://google.aip.dev/216). Prefer output-only states; transitions require a custom POST binding and `FAILED_PRECONDITION` if disallowed. | Partial | Partial | Sanitizers protect `State` on standard writes. `IStateful.State` is a string, not a protobuf enum. Custom methods can return the resource, but the application owns the transition and its error. Schemata's `FailedPreconditionException` returns HTTP 412, not AIP-216's HTTP 400. |

## Caveats

- Parent-scoped routing and a unique registration pattern do not prove that a referenced parent exists or that the caller can access it.
- The default ETag provider uses the concurrency value on the mapped response. Implement both `IFreshness` and `IConcurrency` on that DTO and map the timestamp if the response should carry a computed tag.
- Review emitted field names and presence against the actual adapters. A CLR alias, an attribute, or an SKM declaration does not replace a wire review.

## See also

- [Resource naming](resource-naming.md)
- [Entity traits](../entity/traits.md)
- [Public resource methods](aip-interactions.md#method-selection)
- [Business logic](aip-business-logic.md#requirement-matrix)
