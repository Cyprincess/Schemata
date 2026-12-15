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
schema.UseAuthorization(options => options.Issuer = "https://auth.example.com")
      .UseAuthorizationCodeFlow()
      .UseScim(scim => scim.WithAuthentication().WithAuthorization());
```

The same calls work on builders with custom entity types. Each adapter registers its own `IScimResourceHandler` implementations and brings in the shared feature. A host building another adapter can use `schema.UseScim()` and register `IScimResourceHandler` explicitly. The resource route constraint and `ScimSchemaRegistry` resolve those registrations; installing the protocol alone exposes discovery but does not create a User, Group or Application route.

The feature calls `AddSchemataScim()` for services and controller discovery and `UseSchemataScimErrors()` for error handling and body limits. In a manually composed MVC host, put the SCIM middleware inside the host's exception handler and before controller execution, and map controllers. The services alone do not install the middleware.

## Extension points

Provide these host dependencies before exposing SCIM:

- Configure a host authentication scheme and activate `WithAuthentication()` on the SCIM builder. Pass a scheme name to authenticate explicitly; without one, the controller checks the current `HttpContext.User`. Activation is independent of the domain provider.
- Activate `WithAuthorization()` on the SCIM builder. It checks create, replace, patch and delete using `IScimProvisioningAuthorizer.CanWriteAsync` if registered. Otherwise it checks the authenticated caller with `IPermissionMatcher` for `scim.<resource-type>.<operation>`, using a lower-case type name (`user`, `group` or `application`) and the operation `create`, `replace`, `patch` or `delete`. With neither service, the write is denied. These settings apply to the shared SCIM resource controller, not just the adapter whose callback configured it. They do not protect discovery or the unsupported-operation stubs. Registering either policy service by itself does not activate its shared check.
- Supply an `IScimProvisioningDomainProvider` that derives a permitted domain from the caller. The shared write check provides no read permission checks; enforce read admission through host policy and domain resolution. Scope repositories separately if needed. In particular, domain binding does not restrict access to unbound Applications.
- Register `IRepository<ScimProvisioningBinding>` and include the binding entity in the same provider context as the relevant domain entities and dependent repositories. The provider must support a shared unit of work and the isolation requested by the built-in managers. Register repository add advisors to supply `Name` for the selected User, Role and/or Application types. `Name` and the derived canonical name are independent of SCIM `id`.

## Provisioning domains and bindings

`ScimProvisioningBinding` stores `ResourceType`, `ProvisioningDomain`, `EntityUid` and nullable `ExternalId`. The first three form the primary key. `externalId` is supplied by the caller. On writes, the binding store checks `(resourceType, provisioningDomain, externalId)` inside the transaction and rejects a non-null external ID used by another entity with `409 uniqueness`. The lookup index for that triple is not declared unique. The same identifier can be used in another domain or for a different resource type. Omitting `externalId` can leave an ownership-only binding.

The binding store joins the caller's `IUnitOfWork`; it does not open or commit one. It requires an `Applied` result when staging a binding change. The built-in adapters join domain writes and binding changes and commit once. A failure before commit rolls back staged changes under the built-in providers' unit-of-work contract; the HTTP response itself is not part of the transaction. The SCIM handler owns binding removal. Native manager deletion does not remove the binding, so use the SCIM delete path to deprovision a bound resource without leaving its external ID reserved by a stale binding.

| Existing entity | Users and Groups | Applications |
| --- | --- | --- |
| Bound to the caller's domain only | Read and write admitted by the binding check | Read and write admitted by the binding check |
| Bound only to another domain | Omitted from lists; `404` by ID; existing target writes get `403` | Same |
| Unbound | Omitted from lists; `404` by ID; existing target writes get `403` | Visible and writable to an admitted caller. Successful PUT or PATCH attaches a binding, even without `externalId`; DELETE can remove the unbound record. |

If a host inserts bindings for one entity in several domains, the read paths can show that entity in each matching domain, while writes reject the presence of a foreign binding. The adapters do not adopt Users, Groups or Applications by matching a display name.

## Identity users and groups

`ScimUserHandler<TUser>` exposes `userName`, `displayName`, `active` and read-only `groups` alongside the shared attributes. `id` is the User `Uid` and survives username changes. `userName` is required on create and PUT. Omitted `active` defaults to `true` on those operations, so use PATCH to change one attribute without resetting others. `active` changes use the [administrative state lifecycle](identity.md#administrative-state-and-existing-credentials). Provisioning does not confirm a contact or issue sign-in credentials. The User handler rejects password properties, including nested ones, and password PATCH paths with `400 invalidValue` without echoing the supplied value. Other account credentials and stamps are not mapped.

`ScimGroupHandler<TUser, TRole>` maps Identity roles to Groups with `displayName` and direct `members`. `displayName` is required on create and PUT. Renaming updates the role lookup key without renaming the underlying canonical resource. Group creation uses the shared write policy, not the Application permission-delegation policy. It accepts no role claims. Treat membership writes as administrative operations: Identity uses the same role links.

Each supplied `members.value` must be the `id` of an existing User in the same provisioning domain and repository scope. An optional `type` must be `User`; an optional `$ref` is checked for an absolute URI or path ending `/Users/{value}`, without fetching it. Missing and foreign Users, nested Groups, and inconsistent references return `400 invalidValue`. Duplicate IDs are coalesced. User `groups` and Group `members` are projected from the direct links visible in the domain. A Group PUT replaces the membership set; omitting `members` clears it. Because the update compares against the native role's current links, provisioning can remove native links that are not visible in SCIM. Use SCIM-owned groups for memberships you want the client to reconcile.

Identity writes stage through the managers and require `IUserProvisioningStore<TUser>` or `IRoleProvisioningStore<TRole>` on the selected stores as applicable. For Group membership writes, the user and role stores must join the same unit of work. User deletion through SCIM removes its binding and invokes the manager's dependent cleanup; Group deletion does the same for role claims and role links.

## Authorization applications

`ScimApplicationHandler<TApp>` exposes OAuth client registration metadata through a project-defined resource. `/ResourceTypes/Application` identifies these schemas, and `/Schemas` returns both definitions:

- `https://github.com/Cyprincess/Schemata/scim/schemas/2.0/Application`
- `https://github.com/Cyprincess/Schemata/scim/schemas/2.0/ApplicationAuthorization`

The server generates the OAuth `clientId` on create. It is read-only and separate from SCIM `id` and canonical resource name. `grantTypes`, `responseTypes` and `scope` set typed registration metadata; they do not add `Permissions` entries or enable server protocol features. The adapter uses the shared `RegistrationMetadataMapper` and installed registration advisors. Send `jwks` as an array of public keys; the adapter wraps it in the [JWK Set `keys` member](https://www.rfc-editor.org/rfc/rfc7517#section-5.1) for registration metadata. Supply either `jwks` or `jwksUri`, consistent with [RFC 7591 §2](https://www.rfc-editor.org/rfc/rfc7591#section-2). The inline check rejects `kty: "oct"` and known private JWK members. Application responses omit client secrets, registration access tokens, registration management URIs and OAuth tokens.

The ApplicationAuthorization extension contains `permissions`. A PUT that omits the extension preserves existing permissions. When `WithAuthorization()` is active, a change to the collection must also pass `IScimApplicationPermissionAuthorizer`; its default checks `scim.applications.write_permissions` on an authenticated principal via `IPermissionMatcher`. Without activation, that extra check is skipped. An admitted caller can clear permissions with an explicit empty collection. Treat permission reads separately: the extension is projected from stored permissions without a separate delegation check on reads.

`IApplicationManager<TApp>.BeginProvisioning()` opens the built-in serializable write transaction. The Application, its public security metadata and the binding are staged together. Delete invokes the Application mutation owner and its dependent token, grant, subject-mapping and security-row cleanup. Use [Authorization](authorization.md) for dynamic client registration and credentials, and [Transport surfaces](transport-surfaces.md) to choose between native managers, SCIM and application-owned Resource APIs.

## Caveats

### Repository advisor outcomes

An exception raised before commit can abort the provisioning write. A repository advisor that suppresses a write without raising an error can instead produce `NoWrite`. The built-in User and Role stores currently treat that result as success on the primary entity mutation. The Application manager checks for `Applied` on update but not on create or delete. A suppressed delete can therefore remove a SCIM binding without removing the native record. Do not use silent suppression as a provisioning policy; deny writes through the SCIM authorizer instead.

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

List and `.search` share `filter`, `startIndex`, `count` and response projection. Filters resolve against the installed schema and support `eq`, `ne`, `co`, `sw`, `ew`, `pr`, `gt`, `ge`, `lt`, `le`, logical operators, grouping, and value paths like `members[value eq "<user-id>"]`. Compare only advertised attributes: the minimal User schema does not provide `emails` or `name.givenName`. Attribute names and operators are case-insensitive; extension URI keys match exactly. Numeric and date comparisons use typed values; relational operators on Boolean or binary attributes return `400 invalidFilter`. The User handler prepares `userName` comparison values separately; see [username normalization](identity.md#username-normalization).

Use either `attributes` to select response fields or `excludedAttributes` to remove defaults. Projection follows mapping, supports sub-attributes, retains always-returned attributes such as `id` and `schemas`, and strips never-returned attributes. The built-in domain handlers order by `Uid` before slicing their matches. `MaxPageSize` bounds the response, not the number of candidates loaded to evaluate a filter.

Create and PUT discard unknown and read-only attributes, except that `schemas` is retained. PATCH requires a PatchOp document with ordered `add`, `remove` or `replace` operations. The processor modifies a copy before the handler stages the domain write. Use `add` or `replace` with an attribute path, or with an object value at the root; `remove` requires a path. Removal of an absent ordinary attribute or an unmatched member is a no-op. An unmatched filtered replacement returns `400 noTarget`. There are no array indexes or JSON Patch `move` operations.

## Common provisioning tasks

- **Reconcile a directory user.** Create a User with `userName` and the directory's `externalId`. On later runs, search that collection with `externalId eq "directory-123"`, save its returned `id`, and PATCH the known ID. A different provisioning domain cannot update that User by knowing its ID.
- **Deactivate or reactivate an account.** PATCH `active` to `false` or `true`. Use PATCH rather than replacing the full representation. Temporary lockout is separate, and existing credentials are not all revoked synchronously.
- **Reconcile membership.** Create a Group and pass existing same-domain User IDs as `members[].value`. PATCH `members` to add a direct User, or remove one with a `members[value eq "<user-id>"]` path. Use PUT with the complete list when the client owns the entire membership set.
- **Provision an OAuth client.** Send public metadata to `/Applications`. Save the returned SCIM `id` for updates and the `clientId` for OAuth use. Provision or rotate credentials separately when the configured client authentication method requires them.

## See also

- [SCIM surface matrix](scim-surface-matrix.md) lists the HTTP routes, error keywords and standards boundaries.
- [Identity](identity.md) describes account lifecycle and username normalization.
- [Authorization](authorization.md) describes OAuth client registration and credential handling.
