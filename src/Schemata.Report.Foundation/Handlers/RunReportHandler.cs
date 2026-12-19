#nullable enable
using System;
using System.Security.Claims;
using System.Collections.Generic;
using Schemata.Abstractions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Exceptions;
using Schemata.Advice;
using Schemata.Insight.Foundation.Execution;
using Schemata.Insight.Foundation.Materialization;
using Schemata.Insight.Foundation.Planning;
using Schemata.Insight.Skeleton.Advisors;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Messaging.Skeleton;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Definitions;
using Schemata.Report.Foundation.Snapshots;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Advisors;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Models;
using Schemata.Abstractions.Advisors;

namespace Schemata.Report.Foundation.Handlers;

/// <summary>Runs the advisor-gated Report definition, planning, materialization, and snapshot pipeline.</summary>
public sealed class RunReportHandler<TReport, TSnapshot, TChunk>(
    IReportDefinitionStore                            definitions,
    InsightPlanBuilder                                plans,
    PlanExecutor                                      executor,
    ReportSnapshotWriter<TReport, TSnapshot, TChunk> writer,
    IOptions<SchemataReportOptions>                   options
) : IRequestHandler<RunReportRequest, ReportResult>
    where TReport : SchemataReport, new()
    where TSnapshot : SchemataReportSnapshot, new()
    where TChunk : SchemataReportSnapshotChunk, new()
{
    static RunReportHandler() {
        ReportLocalization.EnsureRegistered();
    }

    private readonly SchemataReportOptions _options = options.Value;

    public async Task<ReportResult> HandleAsync(
        RunReportRequest  request,
        AdviceContext     context,
        CancellationToken ct = default
    ) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Request);
        var generation = new ReportGenerateContext(
            request.Request, request.Request.Name, request.Kind, request.Principal);
        await Advisor.For<IReportGenerateAdvisor>().RunAsync(context, generation, ct);

        var (report, query) = await ResolveAsync(generation.Request, ct);
        var definitionContext = new ReportDefinitionContext(query, report);
        await Advisor.For<IReportDefinitionAdvisor>().RunAsync(context, definitionContext, ct);
        query = definitionContext.Query;

        var rewrite = new InsightPlanContext(query, await plans.BuildAsync(query, ct));
        await Advisor.For<IInsightPlanAdvisor>().RunAsync(context, rewrite, ct);
        if (generation.Request.Persist && report is not null) {
            return await writer.WriteAsync(
                       report,
                       request.Kind,
                       token => executor.MaterializeAsync(rewrite.Plan, query, generation.Principal, context, ct: token),
                       context,
                       request.Operation,
                       request.IsCancelled,
                       ct);
        }

        return await CollectInlineAsync(rewrite.Plan, query, generation.Principal, context, ct);
    }

    private async ValueTask<ReportResult> CollectInlineAsync(
        PlanNode            plan,
        QueryInsightRequest query,
        ClaimsPrincipal?    principal,
        AdviceContext       context,
        CancellationToken   ct
    ) {
        await using var materialized = await executor.MaterializeAsync(plan, query, principal, context, ct: ct);
        var response = new QueryInsightResponse { Schema = materialized.Schema };
        await foreach (var row in materialized.Rows.WithCancellation(ct)) {
            if (response.Rows.Count >= _options.MaxInlineRows) {
                throw new ReportException("INLINE_ROW_LIMIT", "Report exceeds MaxInlineRows; specify an owning report and rerun with Persist=true.");
            }

            response.Rows.Add(row);
        }

        response.TotalSize = response.Rows.Count;
        return new() { Response = SchemaBuilder.Complete(response) };
    }

    private async ValueTask<(SchemataReport? Report, QueryInsightRequest Query)> ResolveAsync(
        ReportRequest     request,
        CancellationToken ct
    ) {
        Validate(request);
        if (!string.IsNullOrWhiteSpace(request.Name)) {
            var definition = await definitions.ResolveAsync(request.Name, ct)
                             ?? throw new NotFoundException(
                                 ReportResources.REPORT_NOT_FOUND,
                                 new Dictionary<string, string?> { ["name"] = request.Name });
            return (definition.Report, request.Query ?? definition.Query);
        }

        return (null, request.Query ?? throw new InvalidArgumentException(ReportResources.REPORT_NAME_OR_QUERY_REQUIRED));
    }

    internal static void Validate(ReportRequest request) {
        var hasName = !string.IsNullOrWhiteSpace(request.Name);
        if (request.Persist && !hasName) {
            throw new InvalidArgumentException(ReportResources.REPORT_SNAPSHOT_OWNER_REQUIRED);
        }

        if (!request.Persist && hasName == (request.Query is not null)) {
            throw new InvalidArgumentException(ReportResources.REPORT_NAME_OR_QUERY_REQUIRED);
        }
    }
}
