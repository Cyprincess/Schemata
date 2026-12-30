#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Advice;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Insight.Foundation.Execution;
using Schemata.Insight.Foundation.Materialization;
using Schemata.Insight.Skeleton.Models;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Advisors;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Schemata.Report.Skeleton.Models;

namespace Schemata.Report.Foundation.Snapshots;

/// <summary>Writes materialized report rows to bounded persisted snapshot chunks.</summary>
/// <typeparam name="TReport">Persisted report-definition entity type.</typeparam>
/// <typeparam name="TSnapshot">Persisted snapshot-header entity type.</typeparam>
/// <typeparam name="TChunk">Persisted snapshot-chunk entity type.</typeparam>
public sealed class ReportSnapshotWriter<TReport, TSnapshot, TChunk>
    where TReport : SchemataReport
    where TSnapshot : SchemataReportSnapshot, new()
    where TChunk : SchemataReportSnapshotChunk, new()
{
    private readonly SchemataReportOptions                 _options;
    private readonly ReportRetentionEnforcer<TSnapshot, TChunk> _retention;
    private readonly IServiceScopeFactory                  _scopes;
    private readonly TimeProvider                          _time;

    static ReportSnapshotWriter() {
        ReportLocalization.EnsureRegistered();
    }

    /// <summary>Creates a bounded snapshot writer.</summary>
    /// <param name="scopes">Factory creating independent repositories for every persisted write.</param>
    /// <param name="options">Limits for each persisted chunk.</param>
    /// <param name="retention">Write-path cleanup for snapshots governed by parent retention.</param>
    /// <param name="time">Clock stamping snapshot capture times; defaults to the system clock.</param>
    public ReportSnapshotWriter(
        IServiceScopeFactory                         scopes,
        IOptions<SchemataReportOptions>             options,
        ReportRetentionEnforcer<TSnapshot, TChunk> retention,
        TimeProvider?                                time = null
    ) {
        _scopes      = scopes;
        _options     = options.Value;
        _retention = retention;
        _time      = time ?? TimeProvider.System;
    }

    /// <summary>Creates a snapshot header and streams rows to independently committed chunks.</summary>
    /// <param name="report">The report definition that owns the snapshot.</param>
    /// <param name="kind">Whether the snapshot is immediate or scheduled.</param>
    /// <param name="materialize">Callback opening the source stream after the header is durable.</param>
    /// <param name="context">The dispatch's advisor context.</param>
    /// <param name="operation">Optional canonical operation name stored on the header at creation.</param>
    /// <param name="isCancelled">Optional durable cancellation check run at every chunk boundary and at finalization.</param>
    /// <param name="ct">Cancellation token for source materialization and snapshot writes.</param>
    /// <returns>Snapshot reference and response metadata.</returns>
    public async ValueTask<ReportResult> WriteAsync(
        SchemataReport                                           report,
        ReportRunKind                                            kind,
        Func<CancellationToken, ValueTask<MaterializedQuery>>    materialize,
        AdviceContext                                               context,
        string?                                                     operation = null,
        Func<CancellationToken, ValueTask<bool>>?                  isCancelled = null,
        CancellationToken                                           ct = default
    ) {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(report.Name);

        if (_options.ChunkSize <= 0) {
            throw new InvalidOperationException("Report ChunkSize must be greater than zero.");
        }

        var header = CreateHeader(report, kind, operation);
        await CreateHeaderAsync(header, ct);

        var response = new QueryInsightResponse();
        var rows     = new List<IReadOnlyDictionary<string, object?>>(_options.ChunkSize);
        response.Rows = rows;
        var rowCount = 0;
        var chunks   = 0;
        ReportResult result;
        try {
            header.State = SnapshotState.Running;
            await UpdateHeaderAsync(header, ct);

            await using var materialized = await materialize(ct);
            response.Schema = materialized.Schema;
            header.Schema = JsonSerializer.Serialize(materialized.Schema, SchemataJson.Default);
            await UpdateHeaderAsync(header, ct);
            var persistedSchema = response.Schema;

            async Task PublishChunkAsync() {
                SchemaBuilder.Complete(response);
                if (response.Schema != persistedSchema) {
                    header.Schema = JsonSerializer.Serialize(response.Schema, SchemataJson.Default);
                    await UpdateHeaderAsync(header, ct);
                    persistedSchema = response.Schema;
                }
                var encoded = new List<IReadOnlyDictionary<string, object?>>(rows.Count);
                foreach (var row in rows) encoded.Add(InsightValueModel.EncodeRow(row, response.Schema));
                await WriteChunkAsync(header, encoded, chunks, ct);
            }
            await foreach (var row in materialized.Rows.WithCancellation(ct)) {
                rows.Add(row);
                if (rows.Count < _options.ChunkSize) {
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                if (await IsCancelledAsync(isCancelled, ct)) {
                    return await CancelAsync(header, response, rowCount, chunks);
                }

                await PublishChunkAsync();
                rowCount += rows.Count;
                chunks++;
                rows.Clear();
            }

            ct.ThrowIfCancellationRequested();
            if (await IsCancelledAsync(isCancelled, ct)) {
                return await CancelAsync(header, response, rowCount, chunks);
            }

            if (rows.Count > 0) {
                await PublishChunkAsync();
                rowCount += rows.Count;
                chunks++;
                rows.Clear();
            }

            response.TotalSize = rowCount;
            await Advisor.For<IReportSnapshotAdvisor>().RunAsync(
                context,
                new(header, response),
                ct);

            header.State      = SnapshotState.Succeeded;
            header.RowCount   = rowCount;
            header.ChunkCount = chunks;
            header.CapturedAt = _time.GetUtcNow().UtcDateTime;
            await UpdateHeaderAsync(header, ct);
            result = Result(header, response);
        } catch (Exception exception) {
            header.State      = exception is OperationCanceledException ? SnapshotState.Cancelled : SnapshotState.Failed;
            header.Error      = exception is OperationCanceledException ? null : exception.Message;
            header.RowCount   = rowCount;
            header.ChunkCount = chunks;
            header.CapturedAt = null;
            try {
                await UpdateHeaderAsync(header, CancellationToken.None);
            } catch (Exception settlement) {
                throw new AggregateException(exception, settlement);
            }

            throw;
        }

        // Retention reclaims only after the header finalized successfully; its own failure must
        // not flip a settled snapshot to Failed.
        await _retention.EnforceAsync(report, ct);
        return result;
    }

    private static async ValueTask<bool> IsCancelledAsync(
        Func<CancellationToken, ValueTask<bool>>? isCancelled,
        CancellationToken                         ct
    ) {
        return isCancelled is not null && await isCancelled(ct);
    }

    private static ReportResult Result(TSnapshot header, QueryInsightResponse response) {
        return new() {
            Snapshot = header.CanonicalName,
            Response = response,
        };
    }

    private static TSnapshot CreateHeader(SchemataReport report, ReportRunKind kind, string? operation) {
        return new() {
            Report        = report.Name,
            RunKind       = kind,
            State         = SnapshotState.Pending,
            Operation     = operation,
        };
    }

    private async ValueTask<ReportResult> CancelAsync(
        TSnapshot            header,
        QueryInsightResponse response,
        int                  rowCount,
        int                  chunks
    ) {
        header.State      = SnapshotState.Cancelled;
        header.RowCount   = rowCount;
        header.ChunkCount = chunks;
        response.Rows.Clear();
        await UpdateHeaderAsync(header, CancellationToken.None);
        return Result(header, response);
    }

    private async Task CreateHeaderAsync(TSnapshot header, CancellationToken ct) {
        await using var scope = _scopes.CreateAsyncScope();
        var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<TSnapshot>>();
        RequireHeaderWrite(await mutation.CreateAsync(header, null, ct), header.State);
    }

    private async Task UpdateHeaderAsync(TSnapshot header, CancellationToken ct) {
        await using var scope = _scopes.CreateAsyncScope();
        var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<TSnapshot>>();
        RequireHeaderWrite(await mutation.UpdateAsync(header, null, ct: ct), header.State);
    }

    private static void RequireHeaderWrite(MutationResult result, SnapshotState state) {
        if (result != MutationResult.Applied) {
            throw new FailedPreconditionException(ReportResources.REPORT_SNAPSHOT_HEADER_NOT_APPLIED,
                new Dictionary<string, string?> { ["state"] = state.ToString() });
        }
    }

    private async Task WriteChunkAsync(
        TSnapshot                                             header,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows,
        int                                                   index,
        CancellationToken                                     ct
    ) {
        await using var scope = _scopes.CreateAsyncScope();
        var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<TChunk>>();
        var chunk = new TChunk {
            Report        = header.Report,
            Snapshot      = header.Name,
            Index         = index,
            RowCount      = rows.Count,
            Rows          = JsonSerializer.Serialize(rows, SchemataJson.Default),
        };
        if (await mutation.CreateAsync(chunk, null, ct) != MutationResult.Applied) {
            throw new FailedPreconditionException(ReportResources.REPORT_SNAPSHOT_CHUNK_NOT_APPLIED,
                new Dictionary<string, string?> { ["index"] = index.ToString(CultureInfo.InvariantCulture) });
        }
    }
}
