using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Skeleton.Entities;

namespace Schemata.Report.Skeleton;

/// <summary>Resolves named report definitions and enumerates reports with periodic schedules.</summary>
/// <remarks>
///     The default store checks configuration before the database. <see cref="ResolveAsync" /> and
///     <see cref="ListPeriodicAsync" /> on a replacement store must describe the same effective definitions:
///     a higher-precedence nonperiodic definition suppresses a periodic definition of the same name.
/// </remarks>
public interface IReportDefinitionStore
{
    /// <summary>Resolves a named report and its executable query definition.</summary>
    /// <param name="name">The report name.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The report and query, or <see langword="null" /> when no source defines the name.</returns>
    ValueTask<(SchemataReport Report, QueryInsightRequest Query)?> ResolveAsync(
        string            name,
        CancellationToken ct = default);

    /// <summary>Streams the effective periodic report definitions.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Periodic reports de-duplicated by name.</returns>
    IAsyncEnumerable<SchemataReport> ListPeriodicAsync(CancellationToken ct = default);
}
