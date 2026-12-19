#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;

namespace Schemata.Report.Foundation.Definitions;

/// <summary>Composes ordered report-definition sources with configuration definitions taking precedence.</summary>
/// <remarks>
///     Every <see cref="IReportDefinitionSource" /> is a singleton that scopes internally, so the composite
///     resolves them once at construction. Periodic scheduling follows the same precedence: a definition
///     shadowed for reads by a higher-precedence source is never scheduled.
/// </remarks>
public sealed class CompositeReportDefinitionStore(
    IServiceProvider services
) : IReportDefinitionStore
{
    private readonly IReportDefinitionSource[] _sources = [.. services.GetServices<IReportDefinitionSource>()];

    public ValueTask<(SchemataReport Report, QueryInsightRequest Query)?> ResolveAsync(
        string            name,
        CancellationToken ct = default
    ) {
        return ResolveBeforeAsync(name, _sources.Length, ct);
    }

    internal async ValueTask<SchemataReport?> ResolveBeforeDatabaseAsync<TReport>(string name, CancellationToken ct)
        where TReport : SchemataReport {
        var index = Array.FindIndex(_sources, static source => source is DatabaseReportDefinitionStore<TReport>);
        var selected = await ResolveBeforeAsync(name, index < 0 ? _sources.Length : index, ct);
        return selected?.Report;
    }

    public async IAsyncEnumerable<SchemataReport> ListPeriodicAsync(
        [EnumeratorCancellation] CancellationToken ct = default
    ) {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < _sources.Length; index++) {
            await foreach (var report in _sources[index].ListPeriodicAsync(ct)) {
                var name = report.Name ?? report.CanonicalName;
                if (name is null || !seen.Add(name)) {
                    continue;
                }

                if (await ResolveBeforeAsync(name, index, ct) is not null) {
                    continue;
                }

                yield return report;
            }
        }
    }

    private async ValueTask<(SchemataReport Report, QueryInsightRequest Query)?> ResolveBeforeAsync(
        string name, int end, CancellationToken ct
    ) {
        for (var index = 0; index < end; index++) {
            var selected = await _sources[index].ResolveAsync(name, ct);
            if (selected is not null) return selected;
        }

        return null;
    }
}
