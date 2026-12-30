# Tenancy

Tenancy selects a scoped identity and service provider for a request or background operation. Resolver registration, service overrides, repository isolation, dispatch, actors and cache isolation have distinct activation boundaries.

## Where the code lives

- `src/Schemata.Tenancy.Foundation/Features/SchemataTenancyFeature.cs` and `Middlewares/SchemataTenancyMiddleware.cs`: request binding and feature order.
- `src/Schemata.Tenancy.Foundation/Services/`: `SchemataTenantContextAccessor.cs`, `SchemataTenantServiceScopeFactory.cs`, `SchemataTenantServiceProviderFactory.cs`, `TenantCompositeServiceProvider.cs`, `TenantOpenGenericRegistry.cs` and `MemoryCacheTenantProviderCache.cs`.
- `src/Schemata.Tenancy.Foundation/Handlers/`, `Repository/` and `State/`: catalog operations, row isolation and state profiles.
- `src/Schemata.Tenancy.Dispatch/TenantDispatchExtensions.cs` and `TenantMessageExecutionScopeFactory.cs`: stack-neutral dispatcher and execution-scope adapter.
- `src/Schemata.Tenancy.Actor/TenantActorSystem.cs` and `TenantActorExtensions.cs`: runtime owner and tenant actor registrations.
- `src/Schemata.Tenancy.Caching/Extensions/TenantCacheExtensions.cs` and `TenantCacheBuilder.cs`: tenant cache outlets.

## Enable tenancy

`UseTenancy()` uses `SchemataTenant` and `SchemataTenantHost`. Use `UseTenancy<TTenant>()` to select a tenant subclass, `UseTenancy<TTenant, TTenantHost>()` to select both catalog types, or `UseTenancy<TManager, TTenant, TTenantHost>()` to select a custom `ITenantManager<TTenant>` as well. The entity type parameters need public parameterless constructors.

Compose resolvers explicitly; the feature does not choose a default resolver. It registers the host `TenantIdentity`, tenant catalog handlers, manager, accessors, provider leases and scope factories. It installs request resolution after routing/CORS and before authentication, and principal resolution after default authentication. Service registration uses `Orders.Max`; it has a separate order from middleware.

## Tenant resolution

| Builder extension | Stage | Input |
| --- | --- | --- |
| `UseHeaderResolver()` | Request | Single `x-tenant-id` header value. |
| `UsePathResolver()` | Request | Matched `{Tenant}` route value. |
| `UseQueryResolver()` | Request | Single `Tenant` query value. |
| `UseHostResolver()` | Request | Request host name matched by the tenant catalog. An unmatched host returns no tenant. |
| `UsePrincipalResolver()` | Principal | `Tenant` claims on authenticated identities. |

The GUID-based resolvers reject malformed or empty GUIDs. Repeated header or query values fail. Non-null resolver results must agree within and across stages, and a selected GUID must exist in the tenant catalog. A principal can bind a host-scoped request to a tenant; it cannot override a different selected tenant. If no resolver selects a tenant, the binding remains host-scoped.

When a tenant is selected, the request middleware replaces `HttpContext.RequestServices` with the selected scope while preserving the original request provider. Principal resolution runs after default authentication. When a policy runs through Tenancy's evaluator, it binds again after policy authentication and resolves the evaluator from the resulting request scope before checking access. Tenancy can use the native evaluator even when the host calls `AddAuthorization` after `AddSchemata`. A Tenancy-only host does not need authorization services.

To customize evaluation and retain the tenant binding step, register a tenant `IPolicyEvaluator` under the key `Schemata.Tenancy.PolicyEvaluator`. The host evaluator selected at service finalization is the fallback and keeps its original lifetime. A host that explicitly replaces the unkeyed evaluator after finalization takes over policy evaluation and is responsible for any binding after policy authentication.

A Principal-stage resolver may run more than once and must return a consistent identity. When a host-scoped request selects a tenant during principal resolution, the binding opens the tenant scope for that identity; selecting a different tenant after a tenant scope is already bound fails with `TenantResolveException`. On completion, the middleware restores `HttpContext.RequestServices` and disposes the opened tenant scope.

Both HTTP and ASP.NET-hosted gRPC requests run through the host's configured tenancy middleware. Use header, host, query or an authenticated claim if the corresponding inputs exist on that surface. The path resolver needs an actual `Tenant` route value; ordinary gRPC methods do not get that value from their RPC name. For either transport, tenant selection does not authorize the caller for the selected tenant.

## Tenant entities

`SchemataTenant` has a GUID `Uid` and the pattern `tenants/{tenant}`. `SchemataTenantHost` uses `tenants/{tenant}/hosts/{host}`; its resource leaf projects the normalized `Host`. The catalog is host-owned, including application subclasses. Set or generate the tenant resource `Name` through application policy. Map the selected catalog types in the storage provider. With EF Core, a custom tenant type should be mapped as a root, ignoring the inherited base-typed `Hosts` navigation; when selecting a custom host type, map it as a root as well.

The default manager resolves closed catalog handlers. Catalog writes invalidate snapshots and/or retired provider entries on the appropriate successful mutation path, rather than using the request's tenant database. The provider factory checks the tenant snapshot version when obtaining new leases.

## Per-tenant DI container

`ForAll(configure)` adds host services. `ForTenant(id, configure)` adds overrides for the matching GUID string; `ForTenant((id, services, root) => ...)` contributes overrides during every tenant container build. Identity and a bound catalog accessor are registered before overrides; the factory applies tenant-specific overrides first, then dynamic overrides. A container version pins the tenant snapshot.

The composite checks tenant registrations before falling back to the host scope. Host-registered services still construct their dependencies in host DI; the tenant provider does not clone the host service graph. Register callers and collaborators that need tenant-side constructor dependencies explicitly. A host service reading execution identity can resolve `TenantIdentity` from a final invocation provider passed to the operation. A host-injected `ITenantContextAccessor<TTenant>` is not the tenant container's bound accessor.

Closed overrides can be singleton, scoped or transient. Open-generic type registrations also work, including keyed registrations, when the service and implementation are generic type definitions of the same arity and the implementation is concrete. The registry skips incompatible closures and gives closed tenant registrations precedence for single-service resolution. Open-generic factories and partial generic types are not supported. Unkeyed collections compose host-first and filter host instances whose concrete type is supplied by the tenant, except for options configuration, postconfiguration and validation collections. Keyed collections use the matching tenant entries if present, otherwise host entries.

For closed and open-generic tenant overrides, `[ServiceKey]` receives the actual key used for keyed activation, including a concrete key matched by `KeyedService.AnyKey`. In an unkeyed activation, that parameter resolves as an ordinary dependency or uses its declared default. `[FromKeyedServices]` inherits the activation key or resolves unkeyed if there is no key. `[FromKeyedServices("key")]` requests the indicated key; `[FromKeyedServices(null)]` always requests an unkeyed service. Each dependency lookup checks tenant registrations before falling back to the host.

## Provider lease lifecycle

The provider cache keys a container by tenant ID and snapshot `Timestamp`. Concurrent cache misses for the same version share a build. `ProviderMaxCapacity` defaults to 1,000 and `ProviderSlidingExpiration` to 30 minutes. Capacity pressure, expiry, invalidation and shutdown can retire a provider; its active scopes keep it until leases release. A later lookup can build a replacement without changing the scope of existing work.

`ITenantServiceScopeFactory<TTenant>.CreateAsync(identity, ct)` returns an async scope. The host identity creates a host scope; a tenant identity leases the provider and opens a composite scope over a tenant scope and a fresh host scope. Nested scopes acquire their own leases. Synchronous `Dispose` succeeds when every resolved service and lease supports synchronous disposal, and throws `InvalidOperationException` when asynchronous disposal is required; use `DisposeAsync` whenever services may implement only `IAsyncDisposable`. An async-only composite provider cannot be disposed by synchronous lease release; the rejected provider cleanup remains available to async release. The async path attempts both scope cleanup and lease release if either fails.

## Repository isolation

`UseRepositories(...)` binds a fixed tenant identity to the repository graph. Register each closed repository, its native source, and `IResourceMutation<TEntity>` in the tenant collection when using the resource mutation path. A host mutation resolves its own host repository and cannot join a tenant's unit of work.

For shared tables, rows implement `ITenant`, `IIdentifier` and `IConcurrency` with one explicitly mapped GUID primary key and a mapped, concurrency-checked timestamp. Keep `TenantUid` mapped in storage and exclude it from the application wire model. The add advisor stamps the binding before canonical-name derivation; query advice retains an equality predicate even when ownership filters are suppressed. A host-bound repository with the advisors sees the host's null-tenant rows. Update/delete validate the original stored tenant and staged tenant, reject missing or foreign originals, and use the provider concurrency check to guard the subsequent write. A caller owning a unit of work must abandon or roll back a failed write before reusing any staged changes.

## Database per tenant

Inside `UseRepositories(...)`, `UseDatabase<TTenant, TEntity, TRepository>(configureSource)` can register the repository over a native source specific to the tenant, without requiring `ITenant` on the row. Configure a complete tenant source through `AddRepositorySource<TContext>`; a missing source fails composition instead of using the host database. Keep catalog repositories in the host. The application provisions the tenant databases. A unit of work cannot join repositories with different source or tenant bindings.

Direct ORM queries, raw SQL and bulk access bypass repository advisors. Applications using those paths must enforce their own tenant boundary.

## Tenant execution graphs

Tenant repository overrides do not reconstruct a host-created runner. Register both the closed storage types and the services that use them in the tenant provider. Keep host-wide definitions and registries on the host.

| Component | Tenant registration and operation |
| --- | --- |
| Flow | Register the closed process, token, transition, compensation, participant and source repositories, native sources and mutations used by your host's Flow selection. Call `AddFlowExecution<TProcess,TToken,TTransition,TCompensation,TParticipant,TSource>()` in the tenant collection. Mirror `AddFlowAccessExecution<TProcess,TToken,TParticipant>()` only when Flow authorization is enabled. If using the repository effect recorder, register the matching effect-intent storage and `AddSchemataFlowRepositoryEffectRecorder<TEffectIntent>()` there too. |
| Scheduling | Call `AddSchedulingExecution<TJob,TExecution>()` in the tenant collection. Register tenant repositories, mutation services, an `IJobExecutionStore<TJob,TExecution>` and tenant-bound job handlers there. Enable `UseDispatch()` to preserve scope across scheduled work and lease operations. The hosted initializer scans its host store; the application arranges discovery, recovery and pending dispatch for each tenant's store. Capture of a claimed row overlays its persisted message metadata with the dispatcher's scoped identity. |
| Insight and Report | Use `AddInsightExecution()` or `AddReportExecution<TReport,TSnapshot,TChunk>(registration)` in the tenant collection for the corresponding query or report execution graph. For mapped report methods, also add `AddResourceExecution(resource)` for the matching host resource registrations so the transport's handlers resolve the tenant graph. Configure `UseState` for fixed tenant-specific token protection. |

Execution registrations use the host's dispatch configuration. Install dispatch through the host capability or call `AddDispatch()` on the host when composing execution-only services. If a host handler wrapper and tenant handler resolve as different concrete types, dispatch can see both. The closed Flow graph leaves the Flow actor wrapper to the host. Compose one unkeyed handler per request pair.

## Dispatch bridge

Activate `Schemata.Tenancy.Dispatch` with `tenancy.UseDispatch()`. It installs a tenant execution-scope factory and a propagator that captures the current provider's identity in `tenancy.tenant-id`. An absent item or the value `host` selects host scope; a malformed tenant GUID fails. The factory opens the selected scope through the tenant scope factory, releases its bootstrap scope, and returns the final provider. The propagator validates that the captured identity matches that provider during restore. This metadata selects an execution scope; it is not proof of authorization on a broker or other trust boundary.

The execution [scope runner](dispatch/overview.md#scoped-execution) owns restore, work and cleanup for Event, RabbitMQ and scheduled work. A stream starts a separate selected scope on the first move of each enumeration. Actor callbacks use the same scope factory directly.

The bridge uses the matching `IRequestDispatcherScopeFactory` to bind the host's public dispatcher to the tenant scope and reuses that instance for the scope's lifetime. RabbitMQ stays selected and captures metadata from the tenant provider. Explicit tenant registrations take precedence. A custom host dispatcher without a matching factory stays host-owned, and an absent public dispatcher remains absent. RabbitMQ consumers use `IRequestExecutor` against the restored tenant scope for inbound work.

The rebinder covers unary requests. If an outbound `IStreamDispatcher` or `IEventBus` needs to capture tenant identity, register the chosen implementation as scoped in the tenant collection. Host-created services capture from their host provider even when obtained through tenant fallback. Register handlers and advice that use tenant dependencies in the tenant collection.

## Actor bridge

Install the ordinary actor runtime with `schema.UseActor()`, then enable `tenancy.UseActor()` from `Schemata.Tenancy.Actor`. This also installs the dispatch bridge. A scoped facade selects the host or tenant identity, and the singleton lifetime owner maintains an independent in-process runtime per identity. The same `ActorId(Type, Key)` can address a different activation in another tenant. Idle collection can retire an empty runtime; a retained reference resolves its bound runtime again on the next send.

A retained reference requires explicit, matching message context on every Tell or Ask; its captured activation context is not evidence for a new send. Pass the original invocation provider for self-Ask detection. Sends use the runner to establish execution scope. `IActorSystem.StopAsync` passes the invocation to the selected runtime, which rejects a self-stop and otherwise waits for retirement. The actor restores its captured activation context in a separate scope for `OnStoppedAsync`; it does not inherit the caller's stop context. An activation is not a provider lease: each callback obtains the current provider version for its identity, while a running callback retains its scope through disposal. These runtimes drain accepted turns during graceful retirement and participate in host shutdown through `IActorSystemLifetime`.

For tenant persistence, use `UseActor<TTenant,TActor>()` and `UseActorPersistence<TTenant,TActor>()` on the tenancy builder and register the corresponding repository in the tenant container. For shared tables, `TActor` must implement the tenancy trait and satisfy the shared-table mapping requirements. A database-per-tenant setup can store the default row type in separate databases. See [Actor persistence](actor/overview.md#persistence-is-opt-in).

## Caching bridge

`Schemata.Tenancy.Caching` activates host and tenant key framing through `UseCache()`. The host frame is `v1\x1ehost\x1e{key}` and the tenant frame is `v1\x1etenant\x1e{uid:N}\x1e{key}`, where `\x1e` denotes the record separator. Each outlet has a fixed normalizer. Resolve the keyed `CacheServiceKeys.Backend` only to access the raw, unframed backend. Tenancy alone keeps the original cache registration.

The default outlet uses the host's keyed backend. `UseShared(backend)` borrows an application-owned backend and `UseDedicated(factory)` creates a backend for the tenant provider to dispose after its last lease. They are alternative outlet declarations. Cache TTL and atomic operations are properties of the selected backend.

## Cache, data protection, and state boundaries

`UseState(...)` installs a tenant data-protection profile and can also opt into tenant-owned cookies, bearer tokens, session or antiforgery. Set a nonempty profile-specific `CookiePrefix` even if you need only the profile. The tenant data-protection provider derives purposes `Schemata.Tenancy` and `uid:N` from the required host provider; this separates purposes while sharing its key ring. A token or continuation codec uses that provider only if its execution graph resolves it from the tenant provider. Authentication dispatch selects the provider that owns the scheme. With principal-only resolution, host authentication happens before the principal-stage tenant binding.

For session and antiforgery, enable the corresponding Core middleware. Tenancy selects the branch from the final request provider; the configured tenant branch uses its own options, stores and protector. `UseSessionCache()` supplies a tenant `IDistributedCache` over the tenant outlet. Its synchronous adapter applies the same tenant frame but throws `NotSupportedException` with an asynchronous-only backend. Resolving the adapter does not prove synchronous support. With ASP.NET Core's distributed session, await `ISession.LoadAsync()` before reading or writing session values, so session does not attempt its synchronous fallback.

## Extension points

- `ITenantResolver` and `ITenantManager<TTenant>` customize identity resolution and catalog operations.
- `ITenantServiceProviderFactory<TTenant>` and `ITenantProviderCache` customize provider composition and lease ownership.
- `ITenantServiceRebinder` can adapt recognized host services against the selected tenant provider without replacing the host graph.

## Caveats

- A `TenantResolveException` carries HTTP code 400 and canonical status `FAILED_PRECONDITION`. An HTTP error handler can render the 400. The gRPC interceptor maps failures raised within the RPC; tenancy resolver failures before the RPC do not pass through that interceptor.
- Tenancy prefixes [fallback rate-limit subjects](core/error-model.md#http-transport) with `tenants/{uid:D}/` when the current request scope has a tenant. Host-scoped subjects, explicit lease subjects, and the application's limiter partition selection are unchanged.
- Tenant service scopes cannot isolate consumers that bypass the final provider, share unchecked data across tenants, or accept untrusted selection metadata as caller credentials.

## See also

- [Multi-tenancy guide](../guides/multi-tenancy.md)
- [Multi-tenant setup](../cookbook/multi-tenant-cookbook.md)
- [Scoped streams](dispatch/streams.md)
- [Security](security.md)
