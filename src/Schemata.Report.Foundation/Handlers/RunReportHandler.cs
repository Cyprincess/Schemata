#nullable enable
using System;
using System.Security.Claims;
using System.Collections.Generic;
using Schemata.Abstractions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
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
using Schemata.Dispatch;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Definitions;
using Schemata.Report.Foundation.Runtime;
using Schemata.Report.Foundation.Snapshots;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Advisors;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Schemata.Report.Skeleton.Models;
using Schemata.Abstractions.Advisors;
using Schemata.Scheduling.Skeleton.Entities;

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

        Validate(generation.Request);
        PeriodicSelection? selection = request.PeriodicJob is { } occurrence
            ? await ResolvePeriodicAsync(generation.Request.Name, occurrence, context, ct)
            : null;
        var (report, query) = selection is { } periodic
            ? (periodic.Definition.Report, generation.Request.Query ?? await periodic.Definition.ResolveQueryAsync(ct))
            : await ResolveAsync(generation.Request, ct);
        var definitionContext = new ReportDefinitionContext(query, report);
        await Advisor.For<IReportDefinitionAdvisor>().RunAsync(context, definitionContext, ct);
        query = definitionContext.Query;

        var built = await plans.BuildAsync(query, ct);
        var rewrite = new InsightPlanContext(query, built);
        await Advisor.For<IInsightPlanAdvisor>().RunAsync(context, rewrite, ct);
        if (selection is { } initial && request.PeriodicJob is { } claimed) {
            var current = await ResolvePeriodicAsync(initial.Name, claimed, context, ct);
            if (initial.Revision != current.Revision || !ReferenceEquals(initial.Definition.Source, current.Definition.Source)) {
                throw new FailedPreconditionException();
            }
        }

        var prebound = ReferenceEquals(rewrite.Plan, built);
        if (generation.Request.Persist && report is not null) {
            return await writer.WriteAsync(
                       report,
                       request.Kind,
                       token => prebound
                           ? executor.MaterializeBoundAsync(rewrite.Plan, query, generation.Principal, context, ct: token)
                           : executor.MaterializeAsync(rewrite.Plan, query, generation.Principal, context, ct: token),
                       context,
                       request.Operation,
                       request.IsCancelled,
                       ct);
        }

        return await CollectInlineAsync(rewrite.Plan, query, generation.Principal, context, prebound, ct);
    }

    private async ValueTask<ReportResult> CollectInlineAsync(
        PlanNode            plan,
        QueryInsightRequest query,
        ClaimsPrincipal?    principal,
        AdviceContext       context,
        bool                prebound,
        CancellationToken   ct
    ) {
        await using var materialized = prebound
            ? await executor.MaterializeBoundAsync(plan, query, principal, context, ct: ct)
            : await executor.MaterializeAsync(plan, query, principal, context, ct: ct);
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

    private async ValueTask<(SchemataReport? Report, QueryInsightRequest Query)> ResolveAsync(ReportRequest request, CancellationToken ct) {
        if (!string.IsNullOrWhiteSpace(request.Name)) {
            var definition = await definitions.ResolveAsync(request.Name, ct) ?? throw new NotFoundException(
                ReportResources.REPORT_NOT_FOUND, new Dictionary<string, string?> { ["name"] = request.Name });
            return (definition.Report, request.Query ?? definition.Query);
        }

        return (null, request.Query ?? throw new InvalidArgumentException(ReportResources.REPORT_NAME_OR_QUERY_REQUIRED));
    }

    private async ValueTask<PeriodicSelection> ResolvePeriodicAsync(
        string? name, SchemataJob occurrence, AdviceContext context, CancellationToken ct
    ) {
        if (name is null) throw new FailedPreconditionException();

        if (await definitions.FindScheduledAsync(name, ct, occurrence.Subject) is not { } selected
         || ReportScheduleProjection.Capture(selected.Report) is not { ActivePeriodic: true } projection
         || !projection.Matches(occurrence)) {
            throw new FailedPreconditionException();
        }

        var winner = new PeriodicSelection(selected);
        var services = context.ServiceProvider;
        if (occurrence.CanonicalName is not { } job
         || services.GetService<ReportSchedulingRegistration>()?.ReadJob is not { } read
         || await read(services, job, ct) is not { } current
         || current.Uid != occurrence.Uid || current.ScheduleVersion != occurrence.ScheduleVersion
         || !projection.Matches(current)) {
            throw new FailedPreconditionException();
        }

        return winner;
    }

    private readonly record struct PeriodicSelection(SelectedReport Definition)
    {
        public string? Name { get; } = Definition.Report.Name;
        public (Guid Uid, Guid Stamp, ReportSourceKind Kind, string? Provider, string? Definition) Revision { get; } =
            (Definition.Report.Uid, Definition.Report.Timestamp, Definition.Report.SourceKind, Definition.Report.Provider, Definition.Report.Definition);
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
