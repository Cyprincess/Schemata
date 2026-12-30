# Report transports

Report exposes definition resources and snapshot headers through the Resource transport. Both transports dispatch generation and paged row reads to the same Report handlers. Scheduling exposes the operation used to track generation; it has a separate transport mapping.

## Where the code lives

- `src/Schemata.Report.Http/Features/SchemataReportHttpFeature.cs` and `src/Schemata.Report.Grpc/Features/SchemataReportGrpcFeature.cs` register resources and custom methods.
- `src/Schemata.Report.Foundation/ReportResourceRegistration.cs` defines the exposed methods and snapshot operations.
- `src/Schemata.Report.Http/ReadSnapshotBindingMetadataProvider.cs` and `src/Schemata.Report.Grpc/ReadSnapshotGrpcResponse.cs` adapt the page contract.
- `src/Schemata.Report.Foundation/ReportAuthorizationRegistration.cs` attaches dispatcher policies when enabled on the builder.

## Map the endpoints

Call `MapHttp()` or `MapGrpc()` on the builder returned by `UseReport()`. Map the corresponding
transport separately on the host Scheduling builder if clients must poll operations. With optional
Report authentication and authorization enabled, the resource and method pipelines can check
access before reading data. See [Security](../security.md) for host configuration and providers.

## Remote methods

The table uses the built-in entity types. Custom entity names can change the generated gRPC service
and method names.

| Operation | HTTP | gRPC |
| --- | --- | --- |
| Definition CRUD | Standard methods under `/v1/reports` | `ReportService` standard methods |
| Generate report | `POST /v1/reports:generate` with `name` or `query`, `persist`, and `sync` | `ReportService.GenerateReport` |
| List snapshot headers | `GET /v1/reports/{report}/snapshots` | `SnapshotService.ListSnapshots` |
| Get a snapshot header | `GET /v1/reports/{report}/snapshots/{snapshot}` | `SnapshotService.GetSnapshot` |
| Read snapshot rows | `GET /v1/reports/{report}/snapshots/{snapshot}:read`; `page_size` and `page_token` are query parameters | `SnapshotService.ReadSnapshot` |
| Poll generation | `GET /v1/{operationName}`, with the returned `operations/{operation}` name, when Scheduling HTTP is mapped | `OperationService.GetOperation`, when Scheduling gRPC is mapped |

Report and Snapshot services are in `Schemata.Report.Skeleton.Entities`. The default
`OperationService` is in `Schemata.Scheduling.Skeleton.Entities`. Snapshot headers are read-only
through the built-in transport registration. Chunk rows have no Report endpoint.

`IReportService.GenerateAsync` uses the same closed request as a mounted `generate` method. Without
a Resource mount, Report supplies the standalone contract and applies Report's policy. With a
mount, the Resource registry supplies the contract and selects the scope, authorization target,
and handler for the actual verb. A mounted second verb on that closure shares the contract.
`RunAsync` continues to use its independent Report request.

## Inline result wire

`ReportOperationResult` uses the shared Insight value model for inline response rows and
schema. The remote `RunAsync` reply uses Insight's query response decoder for the inline result.
Dispatch carries `Operation.Response.Output` as text inside its protected reply. The final HTTP
adapter renders the output as a JSON token; gRPC carries the original string. The same projection
applies to synchronous generation and completed scheduled generation. A persisted result instead
identifies the snapshot to read.
`ReportGrpcCustomMethodShould` compares both transports with direct Insight for exact scalar
values and empty and nonempty row sets.

## Snapshot page wire

HTTP uses `ReadSnapshotResponseConverter` to write `rows`, `schema`, and `next_page_token` when
set. gRPC uses a `ReadSnapshotGrpcResponse` surrogate with Rows (1), NextPageToken (2), and
Schema (3). Rows use the shared `DynamicStruct`, `DynamicValue`, and `DynamicList` messages;
schema uses `DynamicFieldDescriptor<FieldType>`. The adapter decodes stored values with the snapshot
schema before mapping them to gRPC, keeping exact decimal and unsigned integer representations.
See [Insight value encodings](../insight/transports.md#dynamic-value-table) for scalar slots and
[Snapshots](snapshots.md#reading-rows) for continuation rules and concurrent read behavior.

`ReportGrpcModelContributor` registers the surrogate on the resource runtime model. That model
supplies both method marshalling and reflection descriptors for mapped services.

## Protocol requirements

The cited AIPs are approved. The classifications cover the mapped Report endpoints.

| Requirement | HTTP | gRPC |
| --- | --- | --- |
| [AIP-122](https://google.aip.dev/122): path-shaped resource names in `name` | **Enforced** for returned Report and Snapshot resource names: the canonical paths omit a leading slash and use plural collection identifiers. The application supplies resource IDs. | **Enforced** for the canonical `name` wire field; the same resource name patterns apply. |
| [AIP-132](https://google.aip.dev/132): child List route and paging fields | **Enforced** for `GET` on the snapshot collection, with the report in the route and paging arguments in the query. | **Enforced** for the `ListSnapshots` method, parent and paging fields. |
| AIP-132: List message naming and descriptor annotations | **Not applicable** to the native HTTP adapter. | **Partial**: generic Resource contracts supply the messages, without the recommended method-signature annotation. |
| [AIP-136](https://google.aip.dev/136): custom method routing and names | **Enforced** for collection `POST :generate` and instance `GET :read`. | **Enforced** for the verb+noun method names. |
| [AIP-158](https://google.aip.dev/158): bounded snapshot row pages and opaque token | **Enforced** for paged rows, optional token, and omission of the token on the final page of a completed snapshot. | **Enforced** for the equivalent unary page fields. |
| AIP-158: reject negative sizes, accept zero as default, and honor a changed size | **Enforced** for row reads: omitted and zero sizes use the effective default and a changed size resumes at the saved position. | **Enforced**: same handler rule. |
| AIP-158: token grants no authorization | **Enforced**: continuation does not skip registered request policy. | **Enforced**: same policy boundary, with identity taken from the server context. |
| [AIP-151](https://google.aip.dev/151): return a trackable operation and expose polling | **Partial**: `generate` returns the framework envelope and Scheduling can expose a polling route. HTTP writes the result inside `response.output`, not as an `Any` mapping. | **Partial**: Scheduling maps a framework `OperationService`, not `google.longrunning.Operations`. |
| AIP-151: use `google.longrunning.Operation` and declare `operation_info` | **Not implemented**: HTTP uses the framework envelope. The protobuf annotation is not applicable to HTTP itself. | **Not implemented**: the return type is a code-first framework message, without `google.longrunning.operation_info`. |

## See also

- [Generation](generation.md)
- [Snapshots](snapshots.md)
- [Scheduling HTTP transport](../scheduling/http.md)
- [Scheduling gRPC transport](../scheduling/grpc.md)
