#nullable enable
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Models;
using Schemata.Scheduling.Skeleton;
using static Schemata.Abstractions.SchemataConstants;
using Schemata.Abstractions.Advisors;

namespace Schemata.Report.Foundation.Handlers;

/// <summary>Handles the AIP-136 report generation request through the Report command pipeline.</summary>
public sealed class GenerateHandler<TReport, TSnapshot, TChunk>(
    IRequestExecutor executor,
    IServiceProvider services
) : IRequestHandler<GenerateReportRequest, Operation>
    where TReport : SchemataReport, new()
    where TSnapshot : SchemataReportSnapshot, new()
    where TChunk : SchemataReportSnapshotChunk, new()
{
    static GenerateHandler() {
        ReportLocalization.EnsureRegistered();
    }

    public async Task<Operation> HandleAsync(GenerateReportRequest request, AdviceContext advice, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(request);
        var reportRequest = new ReportRequest {
            Name    = request.Name,
            Query   = request.Query,
            Persist = request.Persist,
        };
        RunReportHandler<TReport, TSnapshot, TChunk>.Validate(reportRequest);
        if (!request.Sync) {
            var scheduler = advice.ServiceProvider.GetService<IScheduler>()
                            ?? throw new FailedPreconditionException(ReportResources.REPORT_SCHEDULER_REQUIRED);
            var serializerOptions = advice.ServiceProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
            var context = new JobContext {
                ExecutionUid = Guid.NewGuid(),
                Method       = Verbs.Generate,
                ArgsJson     = JsonSerializer.Serialize(reportRequest, serializerOptions),
            };
            var scheduled = await scheduler.TriggerAsync<ReportGenerationJob<TReport, TSnapshot, TChunk>>(context, advice, ct);
            return OperationMapper.FromExecution(scheduled);
        }

        var operationService = services.GetService<IOperationService>()
                               ?? throw new FailedPreconditionException(ReportResources.REPORT_OPERATION_SERVICE_REQUIRED);
        return await operationService.ExecuteAsync(Verbs.Generate, async (operation, token) => {
            var result = await executor.ExecuteAsync<RunReportRequest, ReportResult>(
                new(reportRequest, request.Principal) { Operation = operation.CanonicalName }, advice, token);
            return ReportOperationResult.Serialize(result, services);
        }, ct);
    }
}
