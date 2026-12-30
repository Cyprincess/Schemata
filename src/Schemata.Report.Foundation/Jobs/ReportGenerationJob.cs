#nullable enable
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Runtime;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Schemata.Report.Skeleton.Models;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Report.Foundation.Jobs;

/// <summary>Restart-durable scheduled report executor for one-shot and periodic generations.</summary>
/// <typeparam name="TReport">Persisted report-definition entity type.</typeparam>
/// <typeparam name="TSnapshot">Persisted snapshot-header entity type.</typeparam>
/// <typeparam name="TChunk">Persisted snapshot-chunk entity type.</typeparam>
[ScheduledJob(ReportJobKeyResolver.Key)]
public sealed class ReportGenerationJob<TReport, TSnapshot, TChunk>(
    IOptions<SchemataReportOptions> options
) : IScheduledJob
    where TReport : SchemataReport, new()
    where TSnapshot : SchemataReportSnapshot, new()
    where TChunk : SchemataReportSnapshotChunk, new()
{
    public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(parent);

        var services          = parent.ServiceProvider;
        var serializerOptions = services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var (request, kind)   = ReadRequest(context, serializerOptions);
        SchemataJob? periodic = null;
        if (kind == ReportRunKind.Scheduled && context.Execution is { OccurrenceTime: not null } occurrence
         && context.OccurrenceJob is { } origin && ReportScheduleProjection.IsReportJob(origin)
         && services.GetService<ReportSchedulingRegistration>() is { ReadJob: not null }
         && string.Equals(origin.JobKey, ReportJobKeyResolver.ResolveEffectiveKey(services), StringComparison.Ordinal)) {
            if (origin.ScheduleVersion != occurrence.ScheduleVersion) throw new FailedPreconditionException();
            periodic = origin;
        }
        Func<CancellationToken, ValueTask<bool>>? isCancelled = null;
        if (context.ExecutionUid is { } uid && services.GetService<IJobExecutionState>() is { } state) {
            var message = await MessageContexts.CaptureAsync(services, ct);
            isCancelled = token => state.IsCancelledAsync(uid, message, token);
        }

        var executor = services.GetRequiredService<IRequestExecutor>();
        var runRequest = new RunReportRequest(request, null) {
            Kind        = kind,
            Operation   = context.Execution?.CanonicalName,
            IsCancelled = isCancelled,
            PeriodicJob = periodic,
        };
        var result = await executor.ExecuteAsync<RunReportRequest, ReportResult>(runRequest, parent, ct);
        if (context.Execution is { } scheduled) {
            if (string.IsNullOrWhiteSpace(result.Snapshot) && result.Response.Rows.Count > options.Value.MaxInlineRows) {
                throw new ReportException("INLINE_ROW_LIMIT", "Report exceeds MaxInlineRows; rerun with Persist=true.");
            }

            scheduled.Output = ReportOperationResult.Serialize(result, services);
        }
    }

    private static (ReportRequest Request, ReportRunKind Kind) ReadRequest(JobContext context, JsonSerializerOptions serializerOptions) {
        if (!string.IsNullOrWhiteSpace(context.ArgsJson)) {
            return (JsonSerializer.Deserialize<ReportRequest>(context.ArgsJson, serializerOptions)
                    ?? throw new JsonException("Report generation arguments are empty."),
                    ReportRunKind.ImmediatePersisted);
        }

        if (context.Variables.TryGetValue("report", out var name) && !string.IsNullOrWhiteSpace(name)) {
            return (new() { Name = name, Persist = true }, ReportRunKind.Scheduled);
        }

        throw new JsonException("Report generation arguments are missing.");
    }
}
