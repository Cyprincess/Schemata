# Validation

The validation pipeline collects field violations and rejects invalid input before work proceeds.
`Schemata.Validation.Skeleton` defines the advisor contract and dispatch hooks.
`Schemata.Validation.FluentValidation` adapts FluentValidation validators to that contract.

## Where the code lives

| Concern | Source |
| --- | --- |
| Advisor chain and exception | `src/Schemata.Validation.Skeleton/ValidationHelper.cs`, `Advisors/IValidationAdvisor.cs`, `Advisors/AdviceValidationErrors.cs`; `src/Schemata.Abstractions/Exceptions/ValidationException.cs` |
| Validator registration and collection | `src/Schemata.Validation.FluentValidation/Extensions/ServiceCollectionExtensions.cs`, `Advisors/AdviceValidation.cs` |
| Request and stream selection | `src/Schemata.Validation.Skeleton/Extensions/ServiceCollectionExtensions.cs`; `src/Schemata.Dispatch/Runtime/RequestExecutor.cs`, `InProcessStreamDispatcher.cs` |
| Resource selection and dry runs | `src/Schemata.Resource.Foundation/Extensions/ServiceCollectionExtensions.cs`, `Advisors/ResourceCreateValidationPipelineAdvisor.cs`, `Advisors/ResourceUpdateValidationPipelineAdvisor.cs`, `ResourceOperationHandler.cs`, `ResourceOperationHandler.Create.cs`, `ResourceOperationHandler.Update.cs` |
| Identity selection | `src/Schemata.Identity.Foundation/Handlers/IdentityOperationHandler.Sign.cs`, `src/Schemata.Identity.Foundation/SchemataSignInManager.cs` |

## Registration

`AddValidator<TValidator>()` finds the implementation's `IValidator<T>` interfaces and
registers it for each. `AddValidator<T, TValidator>()` registers one explicit interface and
requires the implementation to implement it. Both extensions are on `IServiceCollection` in
`Microsoft.Extensions.DependencyInjection` and default to scoped validators.

Different implementations may coexist for one request type. `TryAddEnumerable` deduplicates a
service/implementation pair, so repeating the same registration does not change its lifetime.
The helper also registers the scoped open-generic `IValidationAdvisor<>` collector
`AdviceValidation<>` from the FluentValidation integration. Registering this advisor makes it
available to validation entry points; it does not select arbitrary requests for validation. The
[guide](../guides/validation.md#register-the-validator) shows the service registration on a
resource host.

## Advisor behavior

`IValidationAdvisor<T>` receives the operation, the request and a mutable list of
`ErrorFieldViolation`. `ValidationHelper.ValidateAsync` creates a fresh list and runs the advisors
in ascending `Order`. A `Block` or a nonempty list on ordinary completion becomes
`ValidationException`. `Handle` takes ownership of the result and ends validation without an
automatic exception. Standalone `IValidationAdvisor<T>` collectors can reject the selected
request even when FluentValidation or the terminal advisor is not registered.

1. `AdviceValidation<T>` (100,000,000) resolves all `IValidator<T>` instances. It invokes each
   with a `ValidationContext<T>` containing the operation under `nameof(Operations)` in
   `RootContextData`, and appends the resulting failures.
2. `AdviceValidationErrors<T>` (110,000,000) is an optional early-stop checkpoint that blocks
   the advisor chain once violations exist. Even without it, `ValidationHelper` rejects a
   non-empty violation list unless an advisor explicitly returns `Handle`.

FluentValidation's property name becomes `Field` after applying `Underscore()`. Its error code
becomes `Reason` after removing a trailing `Validator` suffix and applying `Underscore()` and
invariant uppercase. A missing or blank result becomes `VALIDATION_FAILED`. The formatted
validator message becomes `Description`; operands stay in that message. This convention does
not check the length, allowed characters or semantic stability of application-supplied reasons.

### Selected dispatched requests

`AddRequestValidation<TRequest, TResponse>(Operations operation)` selects validation for a
closed request, command or query. `AddStreamValidation<TRequest, TItem>(Operations operation)`
selects validation before a stream handler starts, in each enumeration's execution scope.
These methods come from `Schemata.Validation.Skeleton` and register a keyed advisor at
`RequestPipelineStages.Validation`. Both pass the supplied operation to the advisor chain. A
validation failure during stream admission disposes the execution scope before propagating.

Resource Create and Update install separate, unkeyed advisors that validate their inner request
DTOs. Adding keyed validation to a resource **envelope** adds another stage; it does not replace
the resource's own DTO validation. For a plain non-command, non-query request, the dispatcher
runs the keyed stage when present and calls its handler without the enumerable command/query
advisors.

### Identity requests

Registration validates `RegisterRequest` with `Operations.Create`. Sign-in validates
`LoginRequest` with `Operations.Authenticate`, before alias lookup. These call `ValidationHelper`
directly; register advisors for the request type rather than selecting it with
`AddRequestValidation`. Identity depends on the validation skeleton, not FluentValidation.

## Resource pipeline integration

Default resource Create and Update validation runs after the installed access and sanitization
stages, before idempotency and entity mapping. `WithoutCreateValidation()` and
`WithoutUpdateValidation()` omit the respective request stage at registration time. The
repository's add or update advisors can still validate the mapped entity separately, including
on direct repository calls. `MutationOptions.IgnoreValidation` applies to a repository call,
not to resource request validation. Both request DTO and repository entity validation use
`ValidationHelper`; their advisors run against their own type and operation.

When the write DTO implements `IValidation`, `validate_only: true` selects the default handler's
preview path. The request traverses the applicable authorization, request validation, target,
freshness and mask checks. The selected `IResourceMutation<TEntity>.ValidateAsync` checks the
mapped candidate using Create or Update intent; an authorized `allow_missing` create uses Create
intent. The default mutation owner runs the installed repository add or update advisors, including
entity validation when registered. Owners that replace it should share their read-only rejection
checks with the live path. Write-time constraints, commit races and write-only callbacks remain
live-path concerns.

See the [AIP-163 comparison](resource/aip-interactions.md#create-update-and-delete) and the
[Create](resource/create-pipeline.md) and [Update](resource/update-pipeline.md) pipelines for
preview detail and no-detail outcomes.

Validation rejection appears as HTTP 422 / `INVALID_ARGUMENT`, or as gRPC `INVALID_ARGUMENT`
with `google.rpc.BadRequest` in the rich status. See [Error model](core/error-model.md) for wire
shape, localization and AIP-193 differences.

## Extension points

- Register `IValidationAdvisor<T>` independently of FluentValidation. Use `TryAddEnumerable`
  and choose an `Order` (below 110,000,000 if registering `AdviceValidationErrors<T>` as an early blocker).
- Register additional `IValidator<T>` implementations when they contribute independent rules.
  The collector runs each implementation once per validation pass.

## Caveats

- Validation only runs at selected entry points. A deferred job, direct handler call or custom
  transport must reach a validation entry point before its registered validators can run.
- The default preview path performs no writes or commit callbacks. Keep custom validation advisors
  and owner validation free of external side effects. A replacement handler or advisor that
  handles a request before the default preview branch owns its outcome.

## See also

- [Validation guide](../guides/validation.md) validates a sparse resource request.
- [Create pipeline](resource/create-pipeline.md) places validation among the resource stages.
- [Advice pipeline](core/advice-pipeline.md) describes the shared advisor contract.
