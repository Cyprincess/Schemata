# Security

`UseSecurity()` registers the default permission resolver, permission matcher, access provider, and entitlement provider. A domain builder opts into request authentication and authorization through the shared extensions on `IResourceBuilder` in `Schemata.Core`.

## Where the code lives

- `src/Schemata.Core/Building/ResourceBuilderSecurityExtensions.cs` calls the domain's security-registration delegates.
- `src/Schemata.Security.Skeleton/Advisors/AuthorizationPipelineAdvisor.cs` runs the coarse check.
- `src/Schemata.Resource.Foundation/Advisors/AuthorizeHelper.cs` resolves Resource access and missing-target decisions.
- `src/Schemata.Security.Foundation/Features/SchemataSecurityFeature.cs` registers the defaults and key services.

### Packages

| Package | Role |
| --- | --- |
| `Schemata.Security.Skeleton` | Security contracts, `SecurityOrders`, `AnonymousAccess`, and `ResourceSecurityRegistration` |
| `Schemata.Security.Foundation` | Default providers, credential services, and the `UseSecurity()` feature |
| `Schemata.Core` | Shared `WithAuthentication()` and `WithAuthorization()` builder extensions |
| domain Foundation package | Registers the closed advisors and handler-stage access and entitlement advisors for its request envelopes |

## Enabling security

Call `UseSecurity()` to register the defaults. Activate the two stages independently on a domain builder. In this example, `Bearer` is the name of a scheme the host has already registered:

```csharp
using Microsoft.AspNetCore.Builder;

// In the web host, with Student and its DTOs defined:
builder.UseSchemata(schema => {
    schema.UseSecurity();
    schema.UseResource()
          .WithAuthentication("Bearer")
          .WithAuthorization()
          .MapHttp()
          .Use<Student, StudentRequest, StudentDetail, StudentSummary>();
});
```

`WithAuthentication<TBuilder>(TBuilder, string?)` records the transport scheme when provided and registers the domain's closed authentication advisors. `WithAuthorization<TBuilder>(TBuilder)` registers coarse dispatcher advisors and the domain's handler stages. Both return the same builder type. A builder without a matching `ResourceSecurityRegistration` throws `InvalidOperationException`.

The shared extensions use the domain builder's `ResourceSecurityRegistration` to register authentication or
authorization and, if supplied, set the scheme. Check which stages a given domain exposes; a builder implementing
`IResourceBuilder` is not by itself evidence that a particular verb has a Resource-style authorization pipeline.

## Three authorization responsibilities

Security assigns work according to the information an advisor needs.

| Responsibility | Pipeline position | Behavior |
| --- | --- | --- |
| Authentication | `IRequestPipelineAdvisor<TRequest,TResponse>` before continuation | Checks `Principal.Identity.IsAuthenticated` for a non-anonymous operation and throws `UnauthenticatedException`. |
| Coarse authorization | `IRequestPipelineAdvisor<TRequest,TResponse>` after authentication and before continuation | Resolves the attempted operation and target. A keyed `IResourceTargetPolicy` can supply the decision for an entity type; otherwise the advisor matches the resolved permission through `IPermissionMatcher`. A denial returns `PERMISSION_DENIED`. |
| Target, instance, and row policy | Domain handler stages | Resource List checks a collection target; Create checks the mapped entity; Get, Update, Delete, and instance custom methods check the loaded entity. Entitlement predicates narrow the query before the lookup. |

Both wrap advisors call `AnonymousAccess.IsAnonymous(entity, operation)` themselves. An anonymous operation therefore bypasses authentication and coarse authorization without a marker passed from another advisor. Handler-stage access checks also skip anonymous operations, while entitlement predicates still apply to anonymous queries.

`SecurityOrders` fixes the outer chain order: `Authentication`, `Authorization`, `Sanitize`, `Validation`, `Idempotency`, then the response family. Before segments run in ascending order. After segments unwind in reverse order.

After a Resource instance lookup finds no row, including when entitlement filtering excludes it, the registered missing-target stage calls the access provider with `Stage = Target`, the attempted operation, and the requested name. `Allowed` permits disclosing the miss. Only `Indeterminate` reaches `Stage = Missing`, which includes the canonical parent when derivable from the requested name. The application can then check permission to read the parent's children. A definite denial, or a missing-stage decision other than `Allowed`, returns `PERMISSION_DENIED`. The Resource pipeline never probes the same target's Get permission to decide an Update or Delete denial. An allowed miss proceeds to the verb's missing-row behavior, which may be `NOT_FOUND` or a supported allow-missing path. See [AIP Business Logic](resource/aip-business-logic.md#requirement-matrix) for transport limits.

`SchemataSecurityFeature` registers `IPermissionResolver`, `IPermissionMatcher`, `IAccessProvider<,>`, and `IEntitlementProvider<,>` with `TryAddScoped`.

`DefaultPermissionResolver` makes a kebab-case permission from the CLR entity type name and operation. `DefaultPermissionMatcher` reads `SchemataSecurityOptions.PermissionClaimType`, which defaults to `role`. It supports exact matches and one whole-segment wildcard in a claim with the same number of dot-separated segments; the first segment cannot be a wildcard for permissions with more than two segments.

## Extension points

Replace the resolver or matcher to customize the default coarse and instance permission policy. Register a closed
`IAccessProvider<TEntity, TPayload>` to customize access decisions for one payload type, or replace the open generic to
change the default. An entitlement provider returns a predicate or `null`; domain request stages compose the predicate
into the query container. The second provider type argument is the operation payload, such as `ListRequest` for Resource List.

## Transport and management surfaces

A named authentication scheme adds authenticated-user endpoint policy to non-anonymous operations on each enabled Resource adapter. That transport policy can reject a call before dispatch; the authentication wrap also checks the principal for dispatched requests. Configure the scheme in the host independently from the builder calls.

Native Identity and Authorization managers own administrative mutations. Dynamic client registration, SCIM, IdentityCore endpoints, and Authorization protocol endpoints retain their respective protocol paths. Generic Resource HTTP and gRPC transports remain available to application-owned resource builders.

## Stored resource identity

The host owns `SchemataSecurity.Name` and persisted `SchemataToken.Name`. Supply names explicitly or
register a consumer `IRepositoryAddAdvisor<TEntity>` before `AdviceAddCanonicalName.DefaultOrder`
(120,000,000), using [the repository naming pattern](repository/mutation-pipeline.md#consumer-owned-resource-names).
Framework-created security rows and repository-backed token slots require that same policy. A blank
required `Name` fails canonical-name resolution with `ValidationException`; the framework does not
supply a fallback. `CanonicalName` derives from `Name` using `securities/{security}` or
`tokens/{token}`.

`SchemataSecurity.Key` is a parent-scoped credential label. The `(Parent, Key)` index is separate
from resource identity. `ISecurityStore<TSecurity>` retains canonical-name lookup and parent listing
with optional kind, usage, and status filters. `SecurityStore<TSecurity>` orders parent listings by
descending `CreateTime`, then `Key`. Adding the label field does not add a select-by-key API or
change which credential kinds and statuses an authentication consumer accepts. `Kid` remains a
separate key-material identifier.

## Key rotation

`UseSecurity()` registers `SecurityKeyRotationService<TSecurity>` and the local
`RsaSecurityKeyGenerator<TSecurity>`. Register a replacement `ISecurityKeyGenerator<TSecurity>`
before `UseSecurity()` to obtain material from an external key source. The generator receives a
`SecurityKeyGenerationContext` containing the requested `Parent`, `Usage`, and `Algorithm`; it returns
an unpersisted row carrying the material and its `Kid`.

Call `RotateAsync(parent, usage, algorithm, ct)` for either `SecurityConstants.Usages.Signing` or
`SecurityConstants.Usages.Encryption`. The service captures the current `valid` row's `Uid` and
`Timestamp`, generates the successor, and commits it as `staged` through `ISecurityStore.CreateAsync`.
Consumer add advisors therefore supply its resource `Name`. A staged signing key appears in JWKS but
cannot sign or validate tokens. A staged encryption key cannot encrypt or decrypt tokens.

After the staged commit, one serializable repository transaction activates the successor and retires
the predecessor. The service compares the active row with the captured `Uid` and `Timestamp`, then
uses the predecessor's original `Timestamp` for its update. If the active row changes meanwhile,
activation aborts with `AbortedException`. On activation failure the service attempts to delete a
candidate that is still staged. A successful swap records `ActivationTime` on the successor and
`RetirementTime` on the predecessor. A non-applied update fails the swap before commit.

`SchemataSecurityOptions.RetiredKeyRetention` defaults to seven days. Retired signing and encryption
rows verify and decrypt until `RetirementTime + RetiredKeyRetention`; the boundary instant itself is
expired. A null `RetirementTime` has no retention boundary. JWKS can publish asymmetric signing and
encryption rows that are staged, valid, or retained after retirement. Expired retired and revoked
rows are ineligible. Key selection resolves rows per operation, so revocation takes effect on the
next operation. An eligible symmetric signing key makes Schemata return an empty `keys` array;
symmetric encryption keys are omitted without suppressing other entries. [RFC 7517 §9.2](https://www.rfc-editor.org/rfc/rfc7517.html#section-9.2)
requires protecting symmetric and private key material; the empty-set behavior is Schemata's policy.

Set `RotationInterval` and add one entry per slot to `Rotations` to configure periodic rotation:

```csharp
using System;
using Microsoft.AspNetCore.Builder;
using Schemata.Authorization.Foundation.Services;
using Schemata.Security.Skeleton;

// Inside the host's UseSchemata callback:
schema.UseSecurity(options => {
    options.RetiredKeyRetention = TimeSpan.FromHours(2);
    options.RotationInterval = TimeSpan.FromDays(30);
    options.Rotations.Add(new() {
        Parent = SecurityParents.Issuer("https://as.example"),
        Usage = SecurityConstants.Usages.Signing,
        Algorithm = SecurityConstants.Algorithms.Rsa,
    });
    options.Rotations.Add(new() {
        Parent = SecurityParents.Issuer("https://as.example"),
        Usage = SecurityConstants.Usages.Encryption,
        Algorithm = SecurityConstants.Algorithms.Rsa,
    });
});
```

Security.Foundation registers `SecurityKeyRotationJob<TSecurity>` and adds its periodic registration
to `SchemataSchedulingOptions` when the interval and at least one slot are present. The Scheduling
feature materializes and executes that registration. Each fire calls the same rotation service for
every configured slot.

## Token slots and write outcomes

`SchemataToken.Key` is the semantic slot identifier used by `GetAsync`, `GetOrCreateAsync`,
`SetAsync`, and `RemoveAsync` with `Parent` and `Provider`. The stored entity declares nonunique
indexes on `(Parent, Provider, Key)` and on resource `Name`.
`FindByNameAsync` addresses the resource name, not the slot key. Cache-backed slots return `Key`
without generating `Name` and do not run repository advisors.

Transitions the repository store reports as successful — redemption, rotation, family publication
and invalidation, revocation — require every dependent write to return `MutationResult.Applied`.
A repository advisor that blocks or handles a dependent write fails the transition with
`FAILED_PRECONDITION` while the unit of work rolls back its staged rows. Prune and participant
retirement report only the rows they actually removed.

Existing deployments require a schema and data migration: copy old slot names and credential labels
into their respective `Key` fields, update the associated indexes, and supply independent resource
names while preserving or migrating canonical references. Authorization applications also require
an independent `Name` while retaining their protocol `ClientId`. Schemata provides no automatic
migration or compatibility alias. See the [migration requirements](authorization.md#required-schema-and-data-migration).

The repository token store uses transactional slot lookups and write outcomes. The slot index declarations alone
are not a substitute for the store's coordination and do not establish a database uniqueness guarantee.

The contracts and indexes are in `src/Schemata.Security.Skeleton/Entities/SchemataSecurity.cs`,
`src/Schemata.Security.Skeleton/Entities/SchemataToken.cs`, and
`src/Schemata.Security.Skeleton/Services/ISecurityStore.cs`. The executable store behavior is in
`src/Schemata.Security.Foundation/Stores/{SecurityStore,RepositoryTokenStore,CacheTokenStore}.cs`.

## See also

- [Resource overview](resource/overview.md)
- [Messaging](messaging/overview.md)
- [Access Control](../guides/access-control.md)
