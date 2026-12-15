# Quota accounting

Quota accounts for weighted operations with persisted reservations. Application code reserves capacity, performs work, and commits or releases the reservation. Expiry can recover abandoned reservations. Quota does not automatically meter requests or enforce policies in other components.

## Where the code lives

- `src/Schemata.Quota.Skeleton/IQuotaAccounting.cs`, `IQuotaStore.cs`, `IQuotaAlgorithm.cs`, and `Entities/`: the accounting contracts and persisted records.
- `src/Schemata.Quota.Foundation/Extensions/ServiceCollectionExtensions.cs`: runtime and algorithm registrations.
- `src/Schemata.Quota.Foundation/Runtime/QuotaAccountingService.cs`, `QuotaReservationSettlement.cs`, and `RepositoryQuotaStore.cs`: accounting, settlement, and persistence.
- `src/Schemata.Core/Features/SchemataRateLimitingFeature.cs`: independent in-process rate limiting.

## Activation and storage

Reference `Schemata.Quota.Foundation` and call `UseQuotaAccounting()` on the Schemata builder. In a service-collection host, use `AddSchemataQuotaAccounting()` and supply a `TimeProvider`; Schemata Core already provides its default. Register repositories and provision the account, segment, reservation, reservation item, and ledger entity tables. The default store needs a provider that can join those repositories to one unit of work and apply optimistic updates; ledger reads also require composable repository query roots.

Install [HTTP or gRPC controls](transports.md) only where clients need to invoke accounting remotely. Endpoint mapping does not enable security checks. Scheduling is optional: the accounting runtime registers an expiry job, but can recover expired rows lazily without a scheduler.

## Scope, subject, and policy

`QuotaScope`, `QuotaSubject`, and `QuotaMetric` are opaque application values. A trusted local caller supplies its subject and can supply a scope explicitly for reserve, commit, and release. With no scope supplied, those operations use `IQuotaScopeResolver`; the runtime installs no default. A direct ledger query takes both scope and subject.

Remote controls resolve scope in the host and subject from the request principal. The default `IQuotaSubjectResolver` checks authenticated claims and permits only the caller's own subject. Scope selection and subject delegation are separate decisions. The scope and subject both participate in account and reservation identity.

A charge carries a `QuotaPolicy` with a name, version, algorithm key, capacity, period, and burst. Choose these values in trusted application code. An item's policy snapshot lets settlement use the algorithm and parameters from reserve, even in a later scope.

## Native rate limiting

`UseRateLimiting()` activates the native ASP.NET Core in-process limiter through `Schemata.Core`. Use it to limit traffic at configured endpoints. Durable Quota and native rate limiting are independently activated; limiter rejection does not create a durable reservation or a ledger entry.

## See also

- [Accounting lifecycle](accounting.md)
- [Quota algorithms](algorithms.md)
- [Quota transports](transports.md)
