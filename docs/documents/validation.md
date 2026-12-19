# Validation

The validation pipeline collects field violations and rejects invalid input before work proceeds.
`Schemata.Validation.Skeleton` defines the advisor contract and dispatch hooks.
`Schemata.Validation.FluentValidation` adapts FluentValidation validators to that contract.

## Where the code lives

| Concern | Source |
| --- | --- |
| Advisor chain and exception | `src/Schemata.Validation.Skeleton/ValidationHelper.cs`, `Advisors/IValidationAdvisor.cs`, `Advisors/AdviceValidationErrors.cs`; `src/Schemata.Abstractions/Exceptions/ValidationException.cs` |
| Validator registration and collection | `src/Schemata.Validation.FluentValidation/Extensions/ServiceCollectionExtensions.cs`, `Advisors/AdviceValidation.cs` |
| Request and stream selection | `src/Schemata.Validation.Skeleton/Extensions/ServiceCollectionExtensions.cs`; `src/Schemata.Messaging.Skeleton/Runtime/InProcessRequestDispatcher.cs`, `InProcessStreamDispatcher.cs` |
| Resource selection and dry runs | `src/Schemata.Resource.Foundation/Extensions/ServiceCollectionExtensions.cs`, `Advisors/ResourceCreateValidationPipelineAdvisor.cs`, `Advisors/ResourceUpdateValidationPipelineAdvisor.cs`, `ResourceOperationHandler.cs`, `ResourceOperationHandler.Create.cs`, `ResourceOperationHandler.Update.cs` |
| Identity selection | `src/Schemata.Identity.Foundation/Handlers/IdentityOperationHandler.Sign.cs`, `src/Schemata.Identity.Foundation/SchemataSignInManager.cs` |

## Registration

`AddValidator<TValidator>()` finds the implementation's `IValidator<T>` interfaces and
registers it for each. `AddValidator<T, TValidator>()` registers one explicit interface and
requires the implementation to implement it. Both extensions are on `IServiceCollection` in
`Microsoft.Extensions.DependencyInjection` and default to scoped validators.

Different implementations may coexist for one request type. `TryAddEnumerable` deduplicates a
service/implementation pair, so repeating the same registration does not change its lifetime.
The helper also registers two scoped open-generic `IValidationAdvisor<>` implementations:
`AdviceValidation<>` from the FluentValidation integration and `AdviceValidationErrors<>` from
the skeleton. Registering those advisors makes them available to validation entry points; it
does not select arbitrary requests for validation. The [guide](../guides/validation.md#register-the-validator)
shows the service registration on a resource host.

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
2. `AdviceValidationErrors<T>` (110,000,000) blocks when the list has entries, giving consumers
   a single exception with `BadRequest` details.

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
`RequestPipelineStages.Validation` and the terminal field-violation advisor. Both pass the
supplied operation to the advisor chain. A validation failure during stream admission disposes
the execution scope before propagating.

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

When a resource DTO implements `IValidation` with `ValidateOnly = true`, the default handler
runs the applicable live target, permission, freshness and mask checks and invokes the sorted
repository add or update advisors without staging a mutation. The create branch includes
canonical-name derivation and uniqueness checks. Update with `AllowMissing` uses the create
path when the target is absent. Successful validation marks an identified dispatch as not
written and returns before mutation staging, transaction creation, commit or commit callbacks.

[AIP-163](https://google.aip.dev/163) treats dry runs as an optional method capability, requires
live permission and validation checks, and calls for the live response where feasible.

| Requirement | HTTP | gRPC |
| --- | --- | --- |
| Advertise `validate_only` on mutating requests that support dry runs | **Application responsibility**: the application opts in through the request DTO. | **Application responsibility**: the mapped request DTO supplies the field. |
| Run live permission and validation checks without committing | **Partial**: runs the installed access, payload, entity and repository-advisor checks; cannot observe failures specific to a write or commit. | **Partial**: shares the same dispatch and mutation boundary. |
| Preserve the live response on success | **Partial**: returns HTTP 204 without the live mutation's resource body. | **Partial**: returns a default detail message rather than the persisted projection. |

Validation rejection appears as HTTP 422 / `INVALID_ARGUMENT`, or as gRPC `INVALID_ARGUMENT`
with `google.rpc.BadRequest` in the rich status. See [Error model](core/error-model.md) for wire
shape, localization and AIP-193 differences.

## Extension points

- Register `IValidationAdvisor<T>` independently of FluentValidation. Use `TryAddEnumerable`
  and choose an `Order` below 110,000,000 to add violations before the default blocker.
- Register additional `IValidator<T>` implementations when they contribute independent rules.
  The collector runs each implementation once per validation pass.

## Caveats

- Validation only runs at selected entry points. A deferred job, direct handler call or custom
  transport must reach a validation entry point before its registered validators can run.
- A dry run skips database mutation, not custom advisor code. Keep validation advisors free of
  externally visible side effects, and treat database write-time checks as potentially decisive.

## See also

- [Validation guide](../guides/validation.md) validates a sparse resource request.
- [Create pipeline](resource/create-pipeline.md) places validation among the resource stages.
- [Advice pipeline](core/advice-pipeline.md) describes the shared advisor contract.
