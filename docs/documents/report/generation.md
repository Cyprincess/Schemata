# Report generation

`IReportService` dispatches a named definition or an inline Insight query. `ReportRequest` requires
exactly one of `Name` and `Query`; `Persist` chooses whether rows remain in the response or become a snapshot.

## Where the code lives

- `src/Schemata.Report.Skeleton/IReportService.cs` defines the public facade.
- `src/Schemata.Report.Foundation/DefaultReportService.cs` and `Handlers/RunReportHandler.cs` dispatch and materialize runs.
- `src/Schemata.Report.Foundation/Handlers/GenerateHandler.cs` and `Jobs/ReportGenerationJob.cs` implement operation-backed generation.
- `src/Schemata.Scheduling.Foundation/DefaultOperationService.cs` persists inline operation state.

## `RunAsync`

`RunAsync` dispatches `RunReportRequest` through a resource-method envelope.
`RunReportHandler<TReport, TSnapshot, TChunk>` invokes
`IReportGenerateAdvisor`, resolves the named or inline definition, invokes `IReportDefinitionAdvisor`,
builds an Insight plan, and runs `IInsightPlanAdvisor` rewrites on it. The rewritten plan is what
materializes under the supplied principal; a rejecting advisor stops inline runs, persisted snapshot
generation, and scheduled generation alike. Insight applies its source access and entitlement
providers during that materialization.

| Request shape | Result |
| --- | --- |
| `Name` or `Query`, `Persist = false` | `ReportResult.Response` contains inline rows and schema. `MaxInlineRows` bounds collection. |
| `Name` or `Query`, `Persist = true` | `ReportSnapshotWriter<TReport, TSnapshot, TChunk>` returns a snapshot canonical name in `ReportResult.Snapshot`. |

An inline result that exceeds `MaxInlineRows` throws `ReportException` with reason
`INLINE_ROW_LIMIT`. Use `Persist = true` for larger results. Both paths materialize the unpaged
Insight result; request paging fields do not limit a report's top-level rows.

`ReportGenerateContext.Principal` begins as the caller principal for `RunAsync` and immediate
`Sync = true` generation. Background generation begins with `null`; Scheduling persists generic
message-context strings and request arguments, not a `ClaimsPrincipal`.

The job creates an execution scope from the persisted message context and restores it before
resolving the dispatcher. If protected source access requires a background identity, the
application can carry an identity reference through an `IMessageContextPropagator`. Register an
`IReportGenerateAdvisor` to revalidate that reference in the execution scope and assign
`ReportGenerateContext.Principal`. Reject missing or revoked identities before definition
resolution and snapshot publication. The framework does not create a background principal.

## `GenerateAsync` and operations

`GenerateAsync` dispatches `GenerateReportRequest` through a resource-method envelope, with
`Sync = false`. For asynchronous generation,
`GenerateHandler<TReport, TSnapshot, TChunk>` resolves `IScheduler`, serializes the `ReportRequest`
into a `JobContext`, triggers `ReportGenerationJob<TReport, TSnapshot, TChunk>`, and returns the
pending `Operation`. The job writes the eventual snapshot reference or inline response.

For `Sync = true`, the handler calls `IOperationService.ExecuteAsync`. That service commits a
`Running` execution before invoking inline work. The callback receives the persisted operation,
sets `RunReportRequest.Operation` to its canonical name, and dispatches that request.
The snapshot can therefore reference the actual operation while materialization is running. The
same execution row receives the terminal output or error; cancellation records `Cancelled` and
rethrows. See [Inline operations](../scheduling/persistence.md#inline-operations).

The application supplies execution names through an
`IRepositoryAddAdvisor<SchemataJobExecution>` before `AdviceAddCanonicalName.DefaultOrder`
(120,000,000). `ExecutionUid` is storage identity only. Both generation paths return the persisted
operation name, rather than predicting `operations/{uid}`; `OperationMapper` has no UID fallback.
The snapshot and chunk repositories also need consumer naming advisors when `Persist = true`.

Report and Scheduling use the framework's operation envelope. See the
[transport assessment](transports.md#protocol-requirements) for differences from the shared
Operations protocol.

`ReportGenerationJob<TReport, TSnapshot, TChunk>` uses these run kinds:

| Input to the job | `ReportRunKind` | Persistence behavior |
| --- | --- | --- |
| `JobContext.ArgsJson` from `GenerateHandler` | `ImmediatePersisted` | Replays the request's `Persist` value. |
| `JobContext.Variables["report"]` from a periodic schedule | `Scheduled` | Generates a named report with `Persist = true`. |

## Transport request

`GenerateHandler<TReport, TSnapshot, TChunk>` implements the collection-scoped `generate` method
with `GenerateReportRequest`:

| Property | Meaning |
| --- | --- |
| `Name` | Named definition; mutually exclusive with `Query`. |
| `Query` | Inline `QueryInsightRequest`; mutually exclusive with `Name`. |
| `Persist` | Writes a snapshot when `true`. |
| `Sync` | Runs immediately and returns a terminal `Operation` when `true`; otherwise dispatches a pending operation. |

The handler resolves `IOperationService` before either sync or asynchronous generation. An absent
operation service raises `FailedPreconditionException`, which the HTTP transport returns as 412. See
the [Error Model](../core/error-model.md) for the full exception and status table, including where
Schemata's HTTP codes diverge from `google.rpc.Code`.

The asynchronous handler also resolves `IScheduler`. Enable Scheduling on the host builder for
operation-backed generation. The Report builder's periodic scheduling feature is a separate
activation; see [Report scheduling](scheduling.md).

## See also

- [Definitions](definitions.md) — resolving `Name` and `Query`
- [Snapshots](snapshots.md) — persisted materialization and reads
- [Transports](transports.md) — `POST /v1/reports:generate` and operation polling
- [Scheduling](scheduling.md) — periodic report jobs
