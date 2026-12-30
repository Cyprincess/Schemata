# Error model

Schemata exceptions carry an HTTP code, a canonical status name and structured details. The
HTTP exception middleware renders a JSON envelope; the gRPC interceptor projects mapped
exceptions into a `google.rpc.Status` trailer. OAuth uses a separate protocol envelope.

## Where the code lives

| Concern | Source |
| --- | --- |
| Exception-to-envelope conversion | `src/Schemata.Abstractions/Exceptions/SchemataException.cs`, `ValidationException.cs`; `src/Schemata.Abstractions/Errors/ErrorResponse.cs`, `ErrorBody.cs`, `LocalizedMessageFormatter.cs` |
| Resource errors | `src/Schemata.Common/Errors/SchemataResourceErrors.cs` |
| HTTP error boundary | `src/Schemata.Transport.Http/Features/SchemataTransportHttpFeature.cs`, `Extensions/ApplicationBuilderExtensions.cs`; `src/Schemata.Core/Extensions/ServiceCollectionExtensions.cs` |
| gRPC error boundary | `src/Schemata.Transport.Grpc/Interceptors/ExceptionMappingInterceptor.cs`, `Proto/RpcStatusBuilder.cs` |
| OAuth envelope | `src/Schemata.Authorization.Skeleton/Exceptions/OAuthException.cs`, `Errors/OAuthErrorResponse.cs` |

## Envelope

`ErrorResponse.Error` is an `ErrorBody` containing `code` (HTTP status number), `status`
(canonical `google.rpc.Code` name), `message` (developer text) and `details` (typed entries).
With the standard HTTP transport and no locale request, a default `NotFoundException` produces
an envelope of this form:

```json
{
  "error": {
    "code": 404,
    "status": "NOT_FOUND",
    "message": "The requested resource was not found.",
    "details": [
      {
        "@type": "type.googleapis.com/google.rpc.ErrorInfo",
        "reason": "NOT_FOUND",
        "domain": "schemata"
      },
      {
        "@type": "type.googleapis.com/google.rpc.RequestInfo",
        "request_id": "example-request-id"
      }
    ]
  }
}
```

### Status vs reason

The top-level status classifies the failure. A reason and domain pair gives clients a more
specific identifier. The default `NotFoundException` uses the `NOT_FOUND` resource key as its
reason; `SchemataResourceErrors.NotFound<TEntity>(name)` supplies `RESOURCE_NOT_FOUND` and also
attaches `ResourceInfo` with the entity's singular resource type and the supplied canonical name.
The factory also exposes variants for already existing resources, failed preconditions, denied
permissions and aborted requests. `PermissionDenied` may attach the supplied owner; the
not-found factory leaves it unset. Calling a factory constructs a response error; it does not
perform a permission or existence check.

### Creating and localizing the response

`SchemataException.CreateErrorResponse(requestId, locale)` copies the detail list, fills missing
`ErrorInfo.domain` values from the exception's `Domain`, and adds fallback `ErrorInfo` (reason
from `Status`, defaulting to `INTERNAL`) if the list has none. It appends `RequestInfo` for a
nonblank request ID if none is present. With a valid locale and no existing `LocalizedMessage`,
it tries the explicit message resource key or first reason, then the status key; when it finds
text it adds the localized detail using the error metadata as template arguments. It can also
localize field violations by reason when a template needs no arguments. A missing locale or
unresolvable resource leaves the relevant localized detail absent.

Domain filling and field localization are response-local. The formatter preserves supplied
`ErrorInfo` reason and metadata and fills a missing domain only when the exception supplies
one. It preserves existing field-localized text and adds localized text for field reasons that
resolve to a resource without placeholders. Rendering with a different locale does not mutate
the original error or field-violation objects.

Keyed exception constructors use invariant text for the developer-facing message and attach
named arguments to `ErrorInfo.metadata` when present. Use those arguments for structured values
that callers need; the framework does not extract values back out of free-form messages.

## Detail types

The classes below implement `IErrorDetail` and declare a `type.googleapis.com/google.rpc.*` type
URL with `[Polymorphic]`. HTTP uses the declared URL as `@type`. gRPC packs a corresponding
protobuf message for each recognized type.

| CLR class | Type suffix | Payload |
| --- | --- | --- |
| `BadRequestDetail` | `BadRequest` | Field violations: field, description, reason and optional localized message |
| `DebugInfoDetail` | `DebugInfo` | Stack entries and diagnostic detail supplied by the producer |
| `ErrorInfoDetail` | `ErrorInfo` | Reason, domain and string metadata map |
| `HelpDetail` | `Help` | Links with descriptions and URLs |
| `LocalizedMessageDetail` | `LocalizedMessage` | Locale and message |
| `PreconditionFailureDetail` | `PreconditionFailure` | Violations with type, subject and description |
| `QuotaFailureDetail` | `QuotaFailure` | Violations with subject and optional description, service, metric, ID, dimensions and quota values |
| `RequestInfoDetail` | `RequestInfo` | Request ID and serving data |
| `ResourceInfoDetail` | `ResourceInfo` | Resource type, name, owner and description |
| `RetryInfoDetail` | `RetryInfo` | Retry delay |

`ValidationException` supplies a `BadRequestDetail` and a `VALIDATION_FAILED` reason under
`schemata.validation`. See [Validation](../validation.md#advisor-behavior) for field reason
and path construction. Native rate limiting and durable quota accounting can both produce
`QuotaExceededException`; see [Quota transports](../quota/transports.md) for quota-specific behavior.

## HTTP transport

`SchemataTransportHttpFeature` installs exception handling and request culture middleware. For
exceptions caught by the handler, the response takes the exception's `Code` and serializes its
response with the DI-configured `JsonSerializerOptions`, including the runtime detail shape for
`IErrorDetail` entries. An unexpected exception is replaced with a generic 500 / `INTERNAL`
envelope; the request trace identifier is attached without exposing the original message.
A null response from `CreateErrorResponse` leaves the body empty. The first valid retry delay
becomes `Retry-After` in decimal seconds, rounded up without `Int32` truncation. Unspecified,
negative, and unrepresentable delays are omitted from the shared error details; when none
remain, the handler omits the header.

`UseRateLimiting()` runs the application's rejection callback first. If the callback returns
without starting the response, Core throws `QuotaExceededException`. A nonblank lease subject
from `RateLimitMetadata.Subject` passes through unchanged. Otherwise Core derives a subject from
the authenticated subject claim, name identifier or name, with a client IP fallback.
`IRateLimitSubjectFormatter` registrations from the current request scope then format that fallback
in ascending `Order`, using service enumeration order for ties. The selected endpoint policy and
lease retry metadata supply the quota ID and `RetryInfoDetail`.

| Exception | HTTP code | Canonical status |
| --- | --- | --- |
| `InvalidArgumentException` | 400 | `INVALID_ARGUMENT` |
| `ValidationException` | 422 | `INVALID_ARGUMENT` |
| `NotFoundException` | 404 | `NOT_FOUND` |
| `AlreadyExistsException` | 409 | `ALREADY_EXISTS` |
| `PermissionDeniedException` | 403 | `PERMISSION_DENIED` |
| `UnauthenticatedException` | 401 | `UNAUTHENTICATED` |
| `AbortedException` | 409 | `ABORTED` |
| `FailedPreconditionException` (constructors and `SchemataResourceErrors.PreconditionFailed<TEntity>`) | 412 | `FAILED_PRECONDITION` |
| `FailedPreconditionException.InvalidTransition` and `SchemataResourceErrors.InvalidTransition<TEntity>` | 400 | `FAILED_PRECONDITION` |
| `QuotaExceededException` | 429 | `RESOURCE_EXHAUSTED` |
| `NoContentException` | 204 | `OK` (success, not an error body) |

## gRPC transport

`ExceptionMappingInterceptor` covers unary and streaming calls. It preserves a thrown
`RpcException` and maps request cancellation to `Cancelled`. For a `SchemataException`, it maps
the canonical status name to a numeric code and packs the supported details as protobuf
`Any` messages in `grpc-status-details-bin`. Unrecognized detail types are skipped. Unexpected
exceptions are logged and mapped to an internal error. The interceptor derives locale from
`Accept-Language` and request ID from the HTTP context, like the HTTP exception middleware.

For a selected rate-limited gRPC endpoint, middleware rejection can occur before the interceptor
runs. When the rejection callback leaves the response open and Core raises `QuotaExceededException`,
the gRPC transport sends an HTTP 200 trailers-only gRPC response with `RESOURCE_EXHAUSTED` and
`grpc-status-details-bin`. If the callback starts the response, the transport leaves it intact.

## Protocol requirements

[AIP-193](https://google.aip.dev/193) distinguishes the [canonical status](https://github.com/googleapis/googleapis/blob/master/google/rpc/status.proto),
[status codes and HTTP mappings](https://github.com/googleapis/googleapis/blob/master/google/rpc/code.proto),
and [typed details](https://github.com/googleapis/googleapis/blob/master/google/rpc/error_details.proto).
The comparison below covers the shared exception boundaries, not every source of a transport error.

| Requirement | HTTP | gRPC |
| --- | --- | --- |
| Use the canonical status with the transport-specific envelope | **Partial**: the JSON envelope uses an HTTP `code` and a canonical `status`. Validation uses 422 and ordinary failed preconditions use 412. A raw exception can supply a noncanonical status string. | **Enforced** for mapped exceptions: uses the numeric canonical code and `google.rpc.Status`; an unknown name maps to `INTERNAL`. Pass-through `RpcException` and cancellation can lack a rich trailer. |
| Reject a disallowed business state transition ([AIP-216](https://google.aip.dev/216#state-transition-methods)) | **Enforced** for `InvalidTransition`: HTTP 400 and `FAILED_PRECONDITION`. | **Enforced** for `InvalidTransition`: gRPC `FAILED_PRECONDITION`. |
| Include `ErrorInfo` and at most one detail of each type | **Partial**: the base envelope adds missing `ErrorInfo` and preserves duplicates supplied by producers. | **Partial**: the interceptor packs the base envelope's details without deduplicating them. |
| Use typed detail payloads | **Partial**: standard type URLs are emitted, but fields use snake_case and the retry delay uses the CLR `TimeSpan` representation rather than [ProtoJSON](https://protobuf.dev/programming-guides/json/#wkt) `Duration`. | **Enforced** for the types in the table: the status builder packs each into its standard protobuf message. |
| Keep reason/domain pairs stable and carry dynamic message parameters in metadata | **Application responsibility**: the base constructors and detail types support this; the producer chooses the identifiers, metadata and wording. JSON applies the configured dictionary key policy. | **Application responsibility**: the protobuf adapter copies metadata keys without applying the HTTP naming policy. |
| Supply localized detail and actionable help where called for | **Extension point**: templates and `HelpDetail` are supported; the application decides when to provide localized text, links and metadata. | **Extension point**: the status builder packs the same detail types. |
| Check permission before disclosing existence ([AIP-211](https://google.aip.dev/211)) | **Application responsibility** at the error boundary: factories shape errors, not authorization decisions. | **Application responsibility** at the error boundary; see [resource policy](../resource/aip-business-logic.md) for dispatch behavior. |

The allowed business transitions are **Application responsibility** on both transports.
See [AIP business logic](../resource/aip-business-logic.md#requirement-matrix) for where to
check state and choose the error.

`OAuthException` produces the top-level `error`, `error_description` and `error_uri` shape from
[RFC 6749 §5.2](https://www.rfc-editor.org/rfc/rfc6749.html#section-5.2), with a Schemata `details`
extension when the object is serialized in full. The HTTP description contains only allowed
ASCII characters: the exception replaces excluded characters with percent-encoded UTF-8 bytes.
The exception preserves the producer's `error` and `error_uri` strings. This is **Partial** at the
generic HTTP boundary, which formats the object but does not enforce all OAuth endpoint
requirements; it is **Not applicable** on gRPC because OAuth token errors are HTTP contracts.
See [Authorization](../authorization.md#protocol-requirement-matrix) for endpoint-specific behavior.

## Extension points

- Override `Domain`, supply `ErrorInfoDetail` or use a resource factory to establish stable
  machine-readable errors. Use `MessageResourceKey` for a localization key independent of the
  reason.
- Implement and annotate an `IErrorDetail` subtype for an application-defined HTTP detail.
  `RpcStatusBuilder` has a fixed set of mappings; annotation alone does not enable custom gRPC
  details.
- Override `CreateErrorResponse` to supply a protocol envelope. The gRPC adapter packs details
  only when the result is an `ErrorResponse`.

## Caveats

- Exception middleware does not reshape responses that do not reach it as caught exceptions.
  MVC model binding, authentication challenges and responses which have already started have
  separate boundaries.
- A missing resource is not grounds for embedding sensitive details. Keep caller-visible
  descriptions, metadata and resource identifiers appropriate for the caller's permissions.

## See also

- [JSON serialization](json-serialization.md) covers resolver activation and default JSON options.
- [Transport surfaces](../transport-surfaces.md) lists the transport options and activation points.
