using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;

namespace Schemata.Report.Foundation.Definitions;

/// <summary>Resolves persisted report definitions through a fresh repository scope per call.</summary>
/// <typeparam name="TReport">Persisted report-definition entity type.</typeparam>
public sealed class DatabaseReportDefinitionStore<TReport> : IReportMutationSource<TReport>
    where TReport : SchemataReport
{
    private readonly IServiceScopeFactory _scopes;

    /// <summary>Creates a persisted report-definition store.</summary>
    /// <param name="scopes">Scope factory used to resolve repositories and keyed providers per call.</param>
    public DatabaseReportDefinitionStore(IServiceScopeFactory scopes) { _scopes = scopes; }

    public async ValueTask<(SchemataReport Report, QueryInsightRequest Query)?> ResolveAsync(
        string            name,
        CancellationToken ct
    ) {
        await using var scope = _scopes.CreateAsyncScope();
        var report = await FindAsync(scope.ServiceProvider, name, default, ct);
        return report is null ? null : (report, await ResolveQueryAsync(scope.ServiceProvider, report, ct));
    }

    async ValueTask<QueryInsightRequest> IReportDefinitionSource.ResolveQueryAsync(SchemataReport report, CancellationToken ct) {
        await using var scope = _scopes.CreateAsyncScope();
        return await ResolveQueryAsync(scope.ServiceProvider, report, ct);
    }

    async ValueTask<SchemataReport?> IReportDefinitionSource.FindAsync(string name, QueryOptions options, CancellationToken ct) {
        await using var scope = _scopes.CreateAsyncScope();
        return await FindAsync(scope.ServiceProvider, name, options, ct);
    }

    async ValueTask<SchemataReport?> IReportMutationSource<TReport>.FindByUidAsync(Guid uid, CancellationToken ct) {
        await using var scope = _scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRepository<TReport>>().FirstOrDefaultAsync(
            query => query.Where(candidate => candidate.Uid == uid), ct, new(IgnoreCache: true, IgnoreSoftDelete: true));
    }

    private static ValueTask<TReport?> FindAsync(IServiceProvider services, string name, QueryOptions options, CancellationToken ct) {
        return services.GetRequiredService<IRepository<TReport>>().FirstOrDefaultAsync(
            query => query.Where(candidate => candidate.CanonicalName == name || candidate.Name == name), ct, options);
    }

    public async IAsyncEnumerable<SchemataReport> ListPeriodicAsync(
        [EnumeratorCancellation] CancellationToken ct
    ) {
        await using var scope = _scopes.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<TReport>>();
        await foreach (var report in repository.ListAsync(query => query.Where(candidate => candidate.Periodic), ct)) {
            yield return report;
        }
    }

    private static async ValueTask<QueryInsightRequest> ResolveQueryAsync(
        IServiceProvider serviceProvider,
        SchemataReport   report,
        CancellationToken ct
    ) {
        if (report.SourceKind is ReportSourceKind.Program) {
            var provider = serviceProvider.GetKeyedService<IReportDefinitionProvider>(report.Provider)
                           ?? throw new InvalidOperationException($"Report provider '{report.Provider}' is not registered.");
            return await provider.GetDefinitionAsync(ct);
        }

        if (string.IsNullOrWhiteSpace(report.Definition)) {
            throw new InvalidOperationException($"Report '{report.Name}' has no expression definition.");
        }

        var serializerOptions = serviceProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        return JsonSerializer.Deserialize<QueryInsightRequest>(report.Definition, serializerOptions)
               ?? throw new InvalidOperationException($"Report '{report.Name}' has an invalid expression definition.");
    }
}
