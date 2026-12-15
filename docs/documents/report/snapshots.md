# Report snapshots

A persisted report has one `SchemataReportSnapshot` header and zero or more
`SchemataReportSnapshotChunk` rows. The writer stores each chunk independently, allowing a long
materialization to release each repository unit of work before the next chunk.

## Where the code lives

- `src/Schemata.Report.Foundation/Snapshots/ReportSnapshotWriter.cs` publishes headers and chunks.
- `src/Schemata.Report.Foundation/Snapshots/DefaultReportSnapshotStore.cs` resolves names and reads stored rows.
- `src/Schemata.Report.Foundation/Handlers/ReadSnapshotHandler.cs` and `ReportReadPageToken.cs` implement page reads and continuation binding.
- `src/Schemata.Report.Foundation/Snapshots/ReportRetentionEnforcer.cs` selects and removes retained data.

## Materialization lifecycle

`ReportSnapshotWriter<TReport, TSnapshot, TChunk>.WriteAsync` creates the header as `Pending`, moves
it to `Running`, then writes chunks of at most `SchemataReportOptions.ChunkSize` rows. It stores
`RowCount`, `ChunkCount`, `CapturedAt`, and `SnapshotState.Succeeded` after the materialized source
completes. `IReportSnapshotAdvisor` runs before that final header update.

| Outcome | Header state | Stored detail |
| --- | --- | --- |
| Successful materialization | `Succeeded` | `RowCount`, `ChunkCount`, `CapturedAt`, and schema. |
| Materialization exception | `Failed` | Stores the exception message. Committed chunks are not rolled back. |
| Durable cancellation or cancellation exception | `Cancelled` | Stores completed row and chunk counts. A cancellation exception propagates after the header update. |

`ReportSnapshotWriter` opens a fresh scope for header creation, each header update, and each chunk
write. `DefaultReportSnapshotStore<TReport, TSnapshot, TChunk>` opens scoped repositories for list, header,
chunk, and row-stream reads.

The application assigns missing `Name` values through `IRepositoryAddAdvisor<TSnapshot>` and
`IRepositoryAddAdvisor<TChunk>`, registered with `TryAddEnumerable` before
`AdviceAddCanonicalName.DefaultOrder` (120,000,000). Preserve explicitly supplied names. The writer
adds and commits the header before reading its assigned name into chunk parent references or its
canonical name into the result. Each chunk runs its own repository add pipeline; its `Index` is
ordering data, not a generated resource name. Missing naming policy fails through the normal
canonical-name validation path rather than a framework fallback.

The header's `Operation`, when supplied, is the persisted operation's canonical name. Consumers
should retain stored names and references when migrating existing data, independently of any UID
or chunk-index convention their earlier naming policy used.

The writer publishes the initial schema before any chunk and commits a schema update before
publishing a chunk that refines it. Dynamic fields store typed JSON payloads. Different admitted
scalar kinds can coexist across chunks without rewriting earlier data. Known fields keep
schema-directed JSON. See [Report transports](transports.md#snapshot-page-wire) for the page
encodings.

## Reading rows

Resolve `IReportSnapshotStore` for local reads. `ListAsync` accepts the owning report's canonical
name (`reports/A`); `GetAsync`, `GetChunkAsync`, and `ReadRowsAsync` accept the complete snapshot
name (`reports/A/snapshots/daily`). The default store parses these targets with
`ResourceNameDescriptor`. Malformed names raise `InvalidArgumentException` with the existing
`INVALID_NAME` reason.

Snapshot headers persist the report leaf in `Report`. Chunks persist that report leaf in `Report`
and the snapshot leaf in `Snapshot`; the writer reads both from the committed header. Reads scope
the persisted relation with both fields. `reports/A/snapshots/daily` and
`reports/B/snapshots/daily` can therefore share the leaf `daily` while returning their own headers,
chunks, streams, and pages. A snapshot leaf alone is not an addressable target.

`ReadRowsAsync` streams decoded JSON chunks in index order. The page handler instead reads only the
chunks required to fill the page. It reloads the header afterward to read the latest schema and
rejects a missing or different-UID header. It then restores typed payloads in top-level Dynamic
fields; other JSON cells stay in their stored representation until the relevant wire adapter
processes them. The reads span separate scopes rather than a database snapshot transaction.

| Property | Behavior |
| --- | --- |
| `ReadSnapshotRequest.PageSize` | Uses 1000 when absent, rejects zero or a negative value, and clamps values above `MaxReadPageSize`. A nonpositive configured maximum falls back to 1000. |
| `ReadSnapshotRequest.PageToken` | Opaque cursor carrying a chunk index and row offset, bound to the complete name, snapshot UID, effective page size, and caller. |
| `ReadSnapshotResponse.Rows` | Rows decoded from the chunks needed to fill the page. |
| `ReadSnapshotResponse.NextPageToken` | Set on a full page if another chunk may contain unread data or unread data remains in the current chunk. Unset on the final page of a completed snapshot. |

### Continuation tokens

Send the token back unchanged with the same effective page size. Sizes above the configured
maximum can share the same effective size. The handler reads the current header before decoding
the token so a snapshot recreated under the same name with a different UID rejects the old token
before any chunk read. When the name has no header, the initial lookup returns not found.
Malformed or mismatched tokens and invalid positions return `INVALID_ARGUMENT`; checks that
depend on the offset within a chunk happen after that chunk is read.

HTTP and gRPC forward the trusted server principal; in-process requests supply their caller.
The [shared caller binding](../insight/planning.md#continuation-tokens) uses the default identity.
An authenticated caller without a usable identifier can read a terminal page but cannot issue or
resume a token. Requests still run configured access checks; the token is not a credential.

Report registers DataProtection and uses a different purpose from Insight. Resumption requires a
compatible protector and key ring. Altered, truncated, or foreign-purpose tokens are rejected.
The token holds no explicit expiry or single-use state; a valid same-context token can be reused.
Either transport can consume a token issued by the other when the binding and protector match.
A running header can expose only the chunks committed so far. A continuation issued while the
final chunk count is unknown may lead to a page with no rows.

## Retention

`ReportRetentionEnforcer<TSnapshot, TChunk>` runs on the write path after a successful snapshot. It
uses the resolved report's `ReportRetention` values:

| `ReportRetention` property | Victims |
| --- | --- |
| `MaxCount` | Successful snapshots beyond the newest retained count. |
| `MaxAgeDays` | Successful snapshots older than the age cutoff. |
| Neither value | Successful snapshots remain. |

Failed and cancelled snapshots become victims after
`SchemataReportOptions.IncompleteSnapshotGracePeriod`, which defaults to one day. The enforcer joins
the snapshot and chunk repositories in one unit of work for each victim. Its chunk query matches
both the victim's `Report` and `Name` against each chunk's `Report` and `Snapshot`. It passes that
same outer transaction to every chunk and header resource mutation, then commits once. A failed
delete rolls back that victim's deletions; a same-named snapshot under another report remains.

Retention, including failed and cancelled snapshot cleanup, applies only when the resolved
definition supplies `Retention`. An inline persisted request supplies no retention policy.
A retention failure can fail the caller's run after the new snapshot has already succeeded.

## See also

- [Generation](generation.md) — selecting `Persist = true`
- [Transports](transports.md) — snapshot list, get, and `:read` endpoints
- [Scheduling](scheduling.md) — periodic snapshots
