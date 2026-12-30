using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Skeleton.Entities;

namespace Schemata.Report.Foundation.Definitions;

internal readonly record struct SelectedReport(
    IReportDefinitionSource? Source, SchemataReport Report, QueryInsightRequest? Query = null)
{
    internal ValueTask<QueryInsightRequest> ResolveQueryAsync(CancellationToken ct) =>
        Source is { } source ? source.ResolveQueryAsync(Report, ct) : ValueTask.FromResult(Query
            ?? throw new InvalidOperationException("The selected report has no query."));
}

internal interface IReportDefinitionSource
{
    ValueTask<(SchemataReport Report, QueryInsightRequest Query)?> ResolveAsync(string name, CancellationToken ct);

    ValueTask<SchemataReport?> FindAsync(string name, QueryOptions options, CancellationToken ct);

    ValueTask<QueryInsightRequest> ResolveQueryAsync(SchemataReport report, CancellationToken ct);

    IAsyncEnumerable<SchemataReport> ListPeriodicAsync(CancellationToken ct);
}

internal interface IReportMutationSource<TReport> : IReportDefinitionSource
    where TReport : SchemataReport
{
    ValueTask<SchemataReport?> FindByUidAsync(Guid uid, CancellationToken ct);
}
