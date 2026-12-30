# SCIM provisioning protocol

Use SCIM to provision Identity users and groups or Authorization applications over HTTP. `Schemata.Scim` owns request parsing, discovery, filtering, projection and protocol errors. The domain adapters own authorization beyond the shared write gate, mapping and persistence. See the [SCIM surface matrix](scim-surface-matrix.md) for routes, outcomes and standards boundaries.

## Where the code lives

| Responsibility | Source |
| --- | --- |
| Resource and discovery routes | `src/Schemata.Scim/Controllers/ScimResourceController.cs`, `src/Schemata.Scim/Controllers/ScimDiscoveryController.cs` |
| Protocol errors and bindings | `src/Schemata.Scim/Middleware/ScimErrorMiddleware.cs`, `src/Schemata.Scim/Services/ScimBindingStore.cs` |
| Identity provisioning | `src/Schemata.Identity.Scim/Handlers/ScimUserHandler.cs`, `src/Schemata.Identity.Scim/Handlers/ScimGroupHandler.cs` |
| Application provisioning | `src/Schemata.Authorization.Scim/Handlers/ScimApplicationHandler.cs`, `src/Schemata.Authorization.Scim/Services/ScimApplicationSchema.cs`, `src/Schemata.Authorization.Scim/Services/ScimApplicationMapper.cs` |

## Register a provisioning surface

Install `Schemata.Identity.Scim` for Users and Groups, or `Schemata.Authorization.Scim` for Applications. Call the adapter's `UseScim()` on the corresponding builder. The following fragments go inside the host's `UseSchemata` callback:

```csharp
using Microsoft.AspNetCore.Builder;

// Inside the UseSchemata callback:
schema.UseIdentity()
      .UseScim(scim => scim.WithAuthentication().WithAuthorization());
```

```csharp
using Microsoft.AspNetCore.Builder;

// Inside the UseSchemata callback:
schema.UseSecurity();
schema.UseAuthorization(options => options.Issuer = "https://auth.example.com")
      .UseScim(scim => scim.WithAuthentication().WithAuthorization());
```

The same calls work on builders with custom entity types. Each adapter registers its own `IScimResourceHandler` implementations and brings in the shared feature. A host building another adapter can use `schema.UseScim()` and register `IScimResourceHandler` explicitly. The resource route constraint and `ScimSchemaRegistry` resolve those registrations; installing the protocol alone exposes discovery but does not create a User, Group or Application route.

The feature calls `AddSchemataScim()` for services and controller discovery and `UseSchemataScimErrors()` for error handling and body limits. In a manually composed MVC host, put the SCIM middleware inside the host's exception handler and before controller execution, and map controllers. The services alone do not install the middleware.

## Extension points

Provide these host dependencies before exposing SCIM:

- Configure a host authentication scheme and activate `WithAuthentication()` on the SCIM builder. Pass a scheme name to authenticate explicitly; without one, the controller checks `HttpContext.User`. On failure the controller invokes the selected or default challenge scheme and returns a SCIM `401` body when the scheme leaves the response open. Configure the scheme to supply `WWW-Authenticate` for this HTTP surface. Activation is independent of the domain provider.
- Activate `WithAuthorization()` on the SCIM builder. It checks create, replace, patch and delete using `IScimProvisioningAuthorizer.CanWriteAsync` if registered. Otherwise it checks the authenticated caller with `IPermissionMatcher` for `scim.<resource-type>.<operation>`, using a lower-case type name (`user`, `group` or `application`) and the operation `create`, `replace`, `patch` or `delete`. With neither service, the write is denied. These settings apply to the shared SCIM resource controller, not just the adapter whose callback configured it. They do not protect discovery or the unsupported-operation stubs. Registering either policy service by itself does not activate its shared check.
- Supply an `IScimProvisioningDomainProvider` that derives a permitted domain from the caller. The shared write gate does not authorize reads; enforce read admission through host policy and domain resolution. Scope repositories separately if needed. Unbound Applications are visible to admitted callers, but writes require the Application-specific policy.
- Register `IRepository<ScimProvisioningBinding>` and include the binding entity in the same provider context as the relevant domain entities and dependent repositories. The provider must support a shared unit of work and the isolation requested by the built-in managers. Register repository add advisors to supply `Name` for the selected User, Role and/or Application types. `Name` and the derived canonical name are independent of SCIM `id`.

## Provisioning domains and bindings

`ScimProvisioningBinding` stores `ResourceType`, `ProvisioningDomain`, `EntityUid` and nullable `ExternalId`. The first three form the primary key. `externalId` is supplied by the caller. On writes, the binding store checks `(resourceType, provisioningDomain, externalId)` inside the transaction and rejects a non-null external ID used by another entity with `409 uniqueness`. The lookup index for that triple is not declared unique. The same identifier can be used in another domain or for a different resource type. Omitting `externalId` can leave an ownership-only binding.

The default scoped `IScimBindingStore` shares one unenlisted repository for standalone reads in the scope. Standalone lookups and lists see binding updates committed in the same scope, including through a repository decorator that forwards queries unchanged. With the standard transient repository registration, each transactional read or write resolves a separate repository from the current scope and joins the caller's `IUnitOfWork`. The same scope can perform later operations after a commit or rollback. The caller keeps the scope alive through transaction completion. A host can register its own `IScimBindingStore` instead.

The built-in adapters commit domain writes and binding changes together. A primary write must return `Applied` before dependent writes can proceed. A veto of the primary write or failure to stage a binding change rejects the operation. When the SCIM adapter is installed, the domain deletion lifecycle also removes the resource's bindings in the same unit of work, including deletes through the native manager. A confirmed pre-commit rollback preserves the original records. A response or notification failure after commit does not undo the write.

A stale User or Group write returns `409` without `scimType`; `409 uniqueness` identifies a duplicate value. A rolled-back write leaves its binding and membership changes unapplied. A `409` alone does not prove rollback: an abort reported after commit retains its error status and the write can already be durable.

| Existing entity | Users and Groups | Applications |
| --- | --- | --- |
| Bound to the caller's domain only | Read and write admitted by the binding check | Read and write admitted by the binding check |
| Bound only to another domain | Omitted from lists; `404` by ID; existing target writes get `403` | Same |
| Unbound | Omitted from lists; `404` by ID; existing target writes get `403` | Visible to an admitted caller. PUT, PATCH and DELETE require explicit authorization for the unbound target. A successful PUT or PATCH attaches a binding, even without `externalId`. |

If a host inserts bindings for one entity in several domains, the read paths can show that entity in each matching domain, while writes reject the presence of a foreign binding. The adapters do not adopt Users, Groups or Applications by matching a display name.

## Identity users and groups

`ScimUserHandler<TUser>` exposes `userName`, `displayName`, `active` and read-only `groups` alongside the shared attributes. `id` is the User `Uid` and survives username changes. `userName` is required on create and PUT. Omitted `active` defaults to `true` on those operations, so use PATCH to change one attribute without resetting others. `active` changes use the [administrative state lifecycle](identity.md#administrative-state-and-existing-credentials). Provisioning does not confirm a contact or issue sign-in credentials. The User handler rejects password properties, including nested ones, and password PATCH paths with `400 invalidValue` without echoing the supplied value. Other account credentials and stamps are not mapped.

`ScimGroupHandler<TUser, TRole>` maps Identity roles to Groups with `displayName` and direct `members`. `displayName` is required on create and PUT. Renaming updates the role lookup key without renaming the underlying canonical resource. Group creation uses the shared write policy, not the Application permission-delegation policy. It accepts no role claims. Treat membership writes as administrative operations: Identity uses the same role links.

Each supplied `members.value` must be the `id` of an existing User in the same provisioning domain and repository scope. An optional `type` must be `User`; an optional `$ref` is checked for an absolute URI or path ending `/Users/{value}`, without fetching it. Missing and foreign Users, nested Groups, and inconsistent references return `400 invalidValue`. Duplicate IDs are coalesced. User `groups` and Group `members` are projected from the direct links visible in the domain. A Group PUT replaces the visible membership set; omitting `members` clears those links. Native memberships outside the caller's provisioning domain are not affected by a membership replacement.

User and Group writes open a provisioning transaction through the relevant Identity manager. Its selected store must support `IUserProvisioningStore<TUser>` or `IRoleProvisioningStore<TRole>`, respectively. For Group membership writes, the user and role stores join the same unit of work. User deletion includes Identity's dependent cleanup; Group deletion includes role claims and links.

## Authorization applications

`ScimApplicationHandler<TApp>` exposes OAuth client registration metadata through a project-defined resource. `/ResourceTypes/Application` identifies these schemas, and `/Schemas` returns both definitions:

- `https://github.com/Cyprincess/Schemata/scim/schemas/2.0/Application`
- `https://github.com/Cyprincess/Schemata/scim/schemas/2.0/ApplicationAuthorization`

The server generates the OAuth `clientId` on create. It is read-only and separate from SCIM `id` and canonical resource name. `grantTypes`, `responseTypes` and `scope` set typed registration metadata; they do not add `Permissions` entries or enable server protocol features. The adapter uses the shared `RegistrationMetadataMapper` and installed registration advisors. Send `jwks` as an array of public keys; the adapter wraps it in the [JWK Set `keys` member](https://www.rfc-editor.org/rfc/rfc7517#section-5.1) for registration metadata. Supply either `jwks` or `jwksUri`, consistent with [RFC 7591 §2](https://www.rfc-editor.org/rfc/rfc7591#section-2). The inline check rejects `kty: "oct"` and known private JWK members. Application responses omit client secrets, registration access tokens, registration management URIs and OAuth tokens.

The ApplicationAuthorization extension contains `permissions`. PUT without the extension preserves existing permissions. Changes to permissions and writes against unbound Applications are checked by `IScimApplicationPermissionAuthorizer`, independently of `WithAuthorization()`. The policy receives the current Application, operation, provisioning domain, unbound status, proposed metadata and external ID, and the added and removed permissions. The default requires an authenticated principal and an `IPermissionMatcher` match for `scim.applications.take_over` on an unbound target and `scim.applications.write_permissions` on a nonempty permission delta. When both apply, the caller needs both permissions. Register a custom authorizer to restrict which clients or permission deltas a caller can administer. An authorized caller can clear permissions with an explicit empty collection. Reading stored permissions does not invoke this delegation policy.

The default Application adapter reuses one repository from the current scope for standalone get and search. With the standard transient repositories, reads after a replacement see the committed Application record and provisioning binding, even when the same adapter handled the previous read.

`IApplicationManager<TApp>.BeginProvisioning()` opens the built-in serializable write transaction. The Application, its public security metadata, any required client-secret revocation and the binding are staged together. The shared [client metadata policy](authorization.md#managers) checks effective signing algorithms and authentication-method changes. SCIM does not issue client secrets or registration access tokens. Delete invokes the Application mutation owner and its dependent token, grant, subject-mapping and security-row cleanup. Use [Transport surfaces](transport-surfaces.md) to choose between native managers, SCIM and application-owned Resource APIs.

## Query and write configuration

Set `ScimServiceProviderOptions` through the host's options registration:

| Option | Default | Effect |
| --- | --- | --- |
| `BasePath` | `/scim/v2` | Route root, generated locations and SCIM middleware scope. |
| `DefaultPageSize` | `100` | Default collection GET and `.search` count. |
| `MaxPageSize` | `200` | Caps page size and supplies discovery's `filter.maxResults`. |
| `MaxRequestBodySize` | `1048576` bytes | Positive values limit request bodies on methods including POST, PUT and PATCH; oversize requests can return `413`. |
| `MaxFilterLength` | `8192` UTF-8 bytes | Larger filters return `400 invalidFilter`. |
| `MaxFilterDepth` | `32` | Maximum filter nesting. |
| `MaxFilterNodes` | `256` | Maximum parsed filter node count. |
| `MaxPatchOperations` | `100` | Excess operations return `400 invalidValue`. |
| `DocumentationUri` | unset | Optional documentation link in ServiceProviderConfig. |
| `AuthenticationSchemes` | empty | Descriptions in ServiceProviderConfig; does not activate authentication. |

List and `.search` share `filter`, `startIndex`, `count` and response projection. A `startIndex` below 1 starts at 1. Zero or negative `count` returns the match count and an empty `Resources` array. Filters resolve against the installed schema and support `eq`, `ne`, `co`, `sw`, `ew`, `pr`, `gt`, `ge`, `lt`, `le`, logical operators, grouping, and value paths like `members[value eq "<user-id>"]`. Compare only advertised attributes: the minimal User schema does not provide `emails` or `name.givenName`. Attribute names and operators are case-insensitive; extension URI keys match exactly. Numeric and date comparisons use typed values; relational operators on Boolean or binary attributes return `400 invalidFilter`.

User `userName` comparisons use the [Identity manager's configured username normalization](identity.md#username-normalization) and compare the resulting keys ordinally, including in compound filters. For `co`, `sw` and `ew`, the manager uses the selected normalizer's fragment capability when supplied. Otherwise it uses the ordinary normalization rules. A literal rejected by the selected normalization returns `400 invalidFilter`.

Use either `attributes` to select response fields or `excludedAttributes` to remove defaults. The same rules apply to individual resources and list entries. Sibling sub-attribute selections are combined, including selections under `meta`. Projection retains always-returned attributes such as `id` and `schemas`, and strips never-returned attributes. Write requests validate projection paths before staging a mutation. The built-in domain handlers order by `Uid` before slicing their matches. `MaxPageSize` bounds the response, not the number of candidates loaded to evaluate a filter.

Create and PUT require a `schemas` array containing the resource's primary schema and any required extension schemas. They discard unknown and read-only attributes other than `schemas`. PUT replaces an existing resource and returns `404` for a missing target. PATCH requires a PatchOp document with ordered `add`, `remove` or `replace` operations. Each operation is checked against the schema and applied to the evolving copy. The handler stages a single write only after all operations succeed. Use `add` or `replace` with an attribute path, or with an object value at the root; `remove` requires a path. Removal of an absent ordinary attribute or an unmatched member is a no-op. An unmatched filtered replacement returns `400 noTarget`. There are no array indexes or JSON Patch `move` operations. Discovery schema locations can be followed directly, including those for custom HTTPS schema identifiers. ETag support is advertised as false, and resource responses omit `meta.version`; repository concurrency checks still apply.

## Supported profile and verification

SCIM is the HTTP provisioning API. The framework does not map SCIM RPCs or native raw
Identity/Authorization manager CRUD. Discovery describes the installed resource handlers.
The [five discovery reads](scim-surface-matrix.md#discovery-and-unsupported-paths) return
`403` when `filter` is present and ignore other query controls. Filtering remains available
on installed resource collections.
Collection paging is numeric (`startIndex`, `count`); the server does not implement a SCIM
cursor or events endpoint. Bulk, sorting, password provisioning, nested Groups, the Enterprise
User schema, and ETag preconditions are outside the supported profile. See the
[SCIM surface matrix](scim-surface-matrix.md#discovery-and-unsupported-paths) for HTTP outcomes.

The Identity and Authorization `ScimProviderLifecycleShould` fixtures use SQLite with both
EF Core and LinqToDB. Source cases cover derived Users, Roles and Applications, fresh-scope
manager readback, projection, numeric paging, provisioning-domain checks, rollback after
failed writes or membership changes, and credential redaction. The Authorization fixture
follows DCR through manager and SCIM updates to a token request and checks cross-client
registration-token denial. A separate combined EF Core case exchanges a code for an active
User, then checks that PATCH to `active=false` or DELETE prevents exchange of a previously
unused code. That endpoint-level deactivation case does not cover LinqToDB.

These are in-repository test scenarios, not external interoperability results. External SCIM
client certification has not been run.

## Common provisioning tasks

- **Reconcile a directory user.** Create a User with `userName` and the directory's `externalId`. On later runs, search that collection with `externalId eq "directory-123"`, save its returned `id`, and PATCH the known ID. A different provisioning domain cannot update that User by knowing its ID.
- **Deactivate or reactivate an account.** PATCH `active` to `false` or `true`. Use PATCH rather than replacing the full representation. Temporary lockout is separate, and existing credentials are not all revoked synchronously.
- **Reconcile membership.** Create a Group and pass existing same-domain User IDs as `members[].value`. PATCH `members` to add a direct User, or remove one with a `members[value eq "<user-id>"]` path. Use PUT with the complete list when the client owns the entire membership set.
- **Provision an OAuth client.** Send public metadata to `/Applications`. Save the returned SCIM `id` for updates and the `clientId` for OAuth use. Provision or rotate credentials separately when the configured client authentication method requires them.

## See also

- [SCIM surface matrix](scim-surface-matrix.md) lists the HTTP routes, error keywords and standards boundaries.
- [Identity](identity.md) describes account lifecycle and username normalization.
- [Authorization](authorization.md) describes OAuth client registration and credential handling.
