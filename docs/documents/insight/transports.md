# Transports

Insight Foundation owns planning, execution and canonical exceptions. Transports dispatch the same
query handler and pass `InsightValidationException`, a `SchemataException`, to the shared error
boundary. HTTP JSON and gRPC status trailers retain its reason, domain and metadata.

## Where the code lives

- `src/Schemata.Insight.Http/InsightController.cs` binds HTTP requests and encodes result rows.
- `src/Schemata.Insight.Grpc/InsightGrpcMethods.cs` and `InsightServiceMethodProvider.cs` bind the unary RPC; `Mapping/InsightStructMapper.cs` encodes the response.
- `src/Schemata.Transport.Grpc/DynamicValueMapper.cs` maps dynamic values; `src/Schemata.Insight.Foundation/Linking/InsightLinkContributor.cs` contributes navigation.

## Feature priorities

`SchemataInsightFeature.DefaultPriority` is `Orders.Extension + 90_000_000` = 490,000,000.

| Feature                      | Priority    | Depends on                                               |
| ---------------------------- | ----------- | -------------------------------------------------------- |
| `SchemataInsightFeature`     | 490,000,000 | `SchemataJsonSerializerFeature`                          |
| `SchemataInsightHttpFeature<TInsightSource>` | 490,100,000 | `SchemataInsightFeature<TInsightSource>`, `SchemataTransportHttpFeature` |
| `SchemataInsightGrpcFeature` | 490,200,000 | `SchemataInsightFeature`, `SchemataTransportGrpcFeature` |

Activate `MapHttp()` or `MapGrpc()` on the builder returned by `UseInsight()`. See the
[Insight guide](../../guides/insight.md) for source and expression setup.

## HTTP

`Schemata.Insight.Http.Features.SchemataInsightHttpFeature` registers this assembly's
`InsightController` as an MVC application part. The shared HTTP transport feature supplies exception
handling and JSON wire-name behavior.

`InsightController.QueryAsync` exposes one custom method:

```text
POST /v1/insight:query
```

The action accepts `QueryInsightRequest`, stamps `HttpContext.User`, dispatches through
`IRequestDispatcher` with `HttpContext.RequestAborted`, and serializes `QueryInsightResponse` using
the host JSON options. Insight normalizes enum values to their declared names within its own rows.

### HTTP request shape

```json
{
  "sources": [{ "alias": "s", "name": "students" }],
  "transformations": [
    { "filter": { "source": "age > 20" } },
    { "order_by": "s.age desc, s.full_name" }
  ],
  "selections": [{ "field": "s.full_name" }],
  "page_size": 1
}
```

The default Schemata JSON settings use snake_case names, so `PageSize` is `page_size`,
`NextPageToken` is `next_page_token`, and `TotalSize` is `total_size`.
Use one operation per [transformation](planning.md#transformation-pipeline) at every depth.

With HTTP link projection active, the response uses the [`Link` header syntax](https://www.rfc-editor.org/rfc/rfc8288#section-3).
`self` identifies the query endpoint. `next` carries the new continuation as a `page_token` target
attribute. `prev` carries a token calculated from the incoming token, when an earlier page exists.
The attribute is an input to a new `POST` body, not a GET URL. A final page can still have `prev`.

### Canonical errors

`Planning/InsightValidationException.cs` in `Schemata.Insight.Foundation` owns the classification:

| Insight reason | HTTP code | Canonical status | gRPC status |
| --- | --- | --- | --- |
| `UNKNOWN_SOURCE_NAME` | 404 | `NOT_FOUND` | `NotFound` |
| `UNIMPLEMENTED` | 501 | `UNIMPLEMENTED` | `Unimplemented` |
| other request rejections | 400 | `INVALID_ARGUMENT` | `InvalidArgument` |

`ErrorInfo.reason` retains the Insight reason and `ErrorInfo.domain` is `schemata.insight`.
Named metadata renders the invariant developer message and locale-specific detail from the same
resource template. Transport adapters propagate the domain exception directly.

## gRPC

`InsightGrpcService.QueryAsync` handles the unary Insight query RPC.
`SchemataInsightGrpcFeature` registers `InsightGrpcService` as scoped, registers
`InsightServiceMethodProvider` as an `IServiceMethodProvider<InsightGrpcService>`, and maps the service
with `endpoints.MapGrpcService<InsightGrpcService>()`.

`InsightGrpcMethods.Query` defines the unary method:

| Member       | Value                                |
| ------------ | ------------------------------------ |
| service name | `schemata.insight.v1.InsightService` |
| method name  | `Query`                              |
| request      | `QueryInsightRequest`                |
| response     | `QueryInsightGrpcResponse`           |

## gRPC wire messages

HTTP, the Insight RPC and Report's inline `GenerateReportRequest.Query` use `QueryInsightRequest`.
`SchemataProtoModelConfigurator` registers its public fields for gRPC. The server supplies
`Principal` from the current request; it is absent from the JSON and protobuf contracts.

Root and nested `transformations` use `TransformationSpec`. Set one operation per item:
`filter` takes an expression, `compute` takes computed fields, `group_by` takes a group with
`keys` and `aggregations`, and `order_by` takes a string. Nested `skip` and `top` distinguish
zero from omission. See [Transformation pipeline](planning.md#transformation-pipeline).

The gRPC response uses `DynamicStruct` and `DynamicValue` from `Schemata.Transport.Grpc.Wire`
for dynamic rows. Scalar slots cover string, number, integer, bool and null. `ListValue` is a
`DynamicList` submessage whose `Values` preserve empty-list presence. `StructValue` preserves
empty maps. `DynamicFieldDescriptor<FieldType>` carries the domain field labels, including
`Element` for nested sequence ranks. Report snapshot pages use the same wire shapes.

`InsightStructMapper.ToResponse` encodes the rows of `QueryInsightResponse` through
`DynamicValueMapper` and maps its schema to `DynamicFieldDescriptor<FieldType>` values.

### Dynamic value table

`ScalarValue` in `Schemata.Common` owns scalar classification and exact formatting. Insight's
`InsightValueModel` maps those classifications to the domain `FieldType` and owns rejected-value
errors and HTTP enum projection. `DynamicValueMapper` uses the same scalar table for Insight and
Report. Consumers use `FieldDescriptor.Type` to restore values; string contents do not identify
their type.

| Public value | Schema type | gRPC slot / encoding |
| --- | --- | --- |
| signed integers, byte, ushort, uint | `Int64` | `IntValue` |
| ulong | `UInt64` | `IntValue` through long.MaxValue; unsigned decimal `StringValue` above it |
| float, double | `Double` | `NumberValue` |
| decimal | `Decimal` | invariant exact decimal `StringValue` |
| bool / null | `Bool` / declared nullable type | `BoolValue` / `NullValue` |
| string / char | `String` / `Char` | `StringValue` |
| byte[] | `Bytes` | base64 `StringValue` |
| Guid | `Guid` | `D` format `StringValue` |
| DateTime / DateTimeOffset | `Timestamp` / `DateTimeOffset` | round-trip `O` format `StringValue` |
| TimeSpan | `Duration` | invariant `c` format `StringValue` |
| enum | `Enum` | declared named value `StringValue`; undefined values are rejected |
| map | `Map` or object fields | `StructValue`; map value schema is the `*` child |
| list | `IsList=true` with `Element` descriptor | `ListValue.Values`; nested lists retain each element rank |

HTTP can represent decimal and ulong as JSON numbers, and bytes as base64. Consumers that need
exact values should avoid converting those numbers into a floating-point representation.
`RowMaterializer.NormalizeRow(row, schema)` adapts custom
driver CLR children only through explicit object child descriptors and cached public getter bindings.
Typed dictionaries inside those children use their declared map value types and the map schema's
`*` descriptor. Getter bindings use weak schema-array keys so released result schemas can be collected.
Ignored or undeclared CLR members remain outside the query model. Repository projections use their
declared public type. Unknown objects without a declared object schema and cyclic rows are rejected
before serialization.

Unknown expression and Compute outputs carry `FieldType.Dynamic` from planning onward. Their scalar
alternatives remain distinct through grouping and serialization. Known source fields keep their
existing schema-directed representation. Aliases copy metadata from the selected input path;
nested Group and Compute stages transform child descriptors before result validation.
Source qualifiers come from the plan's declared source aliases and are removed before input-field
metadata lookup, including when an alias matches another public property. Nested grouped output
qualifiers resolve through `IQualifiedExpressionContext` in Expressions.Skeleton, independently of
the dictionary's bare output slots. An aggregate named `o` remains a scalar under bare `o`, while
qualified `o.o` resolves that grouped field. CEL root-member compilation and local field/order lookup
share this precedence; lexical expression locals retain ordinary member resolution. Original
unselected columns remain outside the grouped environment, and rows contain no synthetic alias key.

Persisted JSON containers with mixed known and Dynamic children are traversed by schema. Uniform
JsonElement leaves retain their original numeric/string/container tokens; only Dynamic descendants
are decoded and re-encoded. HTTP response deserialize/serialize cycles preserve that boundary.

HTTP Dynamic values use a typed payload: `{"kind":"int64","value":"1"}` differs from
`{"kind":"string","value":"1"}`. `ScalarPayloadConverter` in Common writes canonical scalar strings
using `ScalarValue.Kind` and `Format`, and restores them using `Parse`. A null payload is JSON null;
maps and lists use `kind=object` with recursively typed children, preserving empty containers.
Named enums retain a symbolic declared name plus the `Enum` label, matching the uniform field's public
name semantics. Dynamic reconstruction represents that pair with `ScalarPayload`; it never loads a
CLR enum type from wire data. Unsupported CLR objects remain rejected.

gRPC Dynamic leaves retain the existing scalar slots and add optional `DynamicValue.TypeLabel`
(field 8), a nullable `ScalarKind` enum. Integer, number, bool and string-backed kinds require their
matching slot. Null and container values carry no scalar label. The reflected proto2 descriptor
publishes enum presence, and `DynamicValueMapper.FromDynamic` rejects conflicting labels or slots.

## Reflection

`InsightServiceMethodProvider` binds the concrete server method with `InsightGrpcMethods.Query`.
The shared reflection services publish the mapped endpoint using `InsightGrpcMethods.Model`, which
also backs the method's marshallers. `grpcurl describe schemata.insight.v1.InsightService` queries
that descriptor when given the host's address.

## Shared query links

`Schemata.Insight.Foundation/Linking/InsightLinkContributor.cs` supplies query navigation for both
`IInsightLinkResult` response shapes. HTTP uses `/v1/insight:query`; gRPC uses
`/schemata.insight.v1.InsightService/Query`. Continuations travel as `page_token` target attributes
and remain in the response body. The HTTP result supplies the incoming token through `ILinkRequest`;
the gRPC resolver reads it from the query. The `self` link omits the token in both transports.

## gRPC errors

The shared `ExceptionMappingInterceptor` consumes the domain exception and writes
`grpc-status-details-bin` containing `google.rpc.Status`. Its `ErrorInfo` carries the same reason,
domain and metadata as the HTTP envelope. `RpcStatusBuilder` maps the canonical `UNIMPLEMENTED`
status to gRPC `Unimplemented`.

## Transformation presence

A transformation selects exactly one operation. An empty `compute` array is treated as absent,
matching gRPC omission of an empty repeated field. Alone it is invalid; alongside a single
other operation it leaves that operation selected. A populated `compute` selects Compute,
so a second operation in the same transformation is invalid. `InsightPlanBuilder` enforces
the shared rule. `CanonicalWireShould` compares HTTP JSON with descriptor-built gRPC requests.

## Protocol requirements

The cited AIPs are approved. These classifications cover the mapped Insight query.

| Requirement | HTTP | gRPC |
| --- | --- | --- |
| [AIP-136](https://google.aip.dev/136): HTTP method and colon verb | **Enforced**: `POST` accepts the potentially large query body and the URI ends in `:query`. | **Not applicable** to the RPC itself. |
| AIP-136: recommended stateless method naming | **Partial**: `/v1/insight:query` uses a prefix and a verb instead of a `:verbNoun` suffix. | **Partial**: the unary `Query` omits the recommended noun. |
| [AIP-158](https://google.aip.dev/158): bounded pages, opaque token, and terminal token | **Enforced**: `page_size` and `page_token` in the request, no usable next token at the end. | **Enforced**: equivalent fields on unary messages. |
| AIP-158: negative size rejection and page-size change on resumption | **Enforced**: negative values are rejected, absent or zero selects the default, and a different size can resume from the saved offset. | **Enforced**: same executor policy. |
| AIP-158: token grants no authorization | **Enforced**: the request re-enters source policy. | **Enforced**: same dispatcher and source checks, with the server principal. |
| [AIP-217](https://google.aip.dev/217): partial results with per-page unreachable names | **Not implemented**: the response carries an `unreachable` field, but the executor does not populate it or offer a partial-success request mode. | **Not implemented**: the adapter copies the field but does not produce partial results. |
| [AIP-193](https://google.aip.dev/193): canonical status and `ErrorInfo` for Insight validation exceptions | **Enforced** for these exceptions through the JSON error envelope. | **Enforced** for these exceptions through `google.rpc.Status` trailers. |
| RFC 8288, §3: HTTP link serialization | **Enforced** for projected query links. `page_token` is a framework-defined target attribute. | **Not applicable** to gRPC metadata serialization. |

## See also

- [Overview](overview.md) — package layout and startup
- [Planning](planning.md) — validation reasons before transport translation
- [Drivers](drivers.md) — source execution and errors
- [gRPC Transport Guide](../../guides/grpc-transport.md) — enabling gRPC in the Student app
