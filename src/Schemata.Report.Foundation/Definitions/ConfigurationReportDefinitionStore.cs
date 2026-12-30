#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Entity.Repository;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;

namespace Schemata.Report.Foundation.Definitions;

/// <summary>Resolves configuration and DSL report definitions from the immutable options snapshot.</summary>
public sealed class ConfigurationReportDefinitionStore : IReportDefinitionSource
{
    private readonly SchemataReportOptions _options;
    private readonly IServiceScopeFactory  _scopes;

    /// <summary>Creates a configuration definition store.</summary>
    /// <param name="scopes">Scope factory used for keyed program-provider resolution.</param>
    /// <param name="options">Configuration snapshot containing DSL registrations.</param>
    public ConfigurationReportDefinitionStore(
        IServiceScopeFactory                 scopes,
        IOptions<SchemataReportOptions> options
    ) {
        _scopes   = scopes;
        _options  = options.Value;
    }

    public async ValueTask<(SchemataReport Report, QueryInsightRequest Query)?> ResolveAsync(
        string            name,
        CancellationToken ct
    ) {
        var registration = Find(name);
        if (registration is null) return null;

        await using var scope = _scopes.CreateAsyncScope();
        var serializerOptions = scope.ServiceProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var report = ToReport(registration, serializerOptions);
        return (report, await ResolveQueryAsync(scope.ServiceProvider, report, serializerOptions, ct));
    }

    async ValueTask<QueryInsightRequest> IReportDefinitionSource.ResolveQueryAsync(SchemataReport report, CancellationToken ct) {
        await using var scope = _scopes.CreateAsyncScope();
        var serializerOptions = scope.ServiceProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        return await ResolveQueryAsync(scope.ServiceProvider, report, serializerOptions, ct);
    }

    private static async ValueTask<QueryInsightRequest> ResolveQueryAsync(
        IServiceProvider services, SchemataReport report, JsonSerializerOptions serializerOptions, CancellationToken ct
    ) {
        if (report.SourceKind is ReportSourceKind.Expression) {
            return report.Definition is { } definition
                ? Materialize(definition, report.Name, serializerOptions)
                : throw new InvalidOperationException($"Report '{report.Name}' has no expression definition.");
        }

        var key = report.Provider ?? report.Name;
        var provider = services.GetKeyedService<IReportDefinitionProvider>(key)
                       ?? throw new InvalidOperationException($"Report provider '{key}' is not registered.");
        return await provider.GetDefinitionAsync(ct);
    }

    async ValueTask<SchemataReport?> IReportDefinitionSource.FindAsync(string name, QueryOptions options, CancellationToken ct) {
        var registration = Find(name);
        if (registration is null) return null;

        await using var scope = _scopes.CreateAsyncScope();
        var serializerOptions = scope.ServiceProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        return ToReport(registration, serializerOptions);
    }

    public async IAsyncEnumerable<SchemataReport> ListPeriodicAsync(
        [EnumeratorCancellation] CancellationToken ct
    ) {
        await using var scope = _scopes.CreateAsyncScope();
        var serializerOptions = scope.ServiceProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var registration in _options.Definitions) {
            ct.ThrowIfCancellationRequested();
            if (seen.Add(registration.Name) && registration.Periodic) {
                yield return ToReport(registration, serializerOptions);
            }

            await Task.CompletedTask;
        }
    }

    private ReportDefinitionRegistration? Find(string name) {
        foreach (var registration in _options.Definitions) {
            if (string.Equals(registration.Name, name, StringComparison.Ordinal)) {
                return registration;
            }
        }

        return null;
    }

    private static SchemataReport ToReport(ReportDefinitionRegistration registration, JsonSerializerOptions serializerOptions) {
        return new() {
            Name           = registration.Name,
            SourceKind     = registration.SourceKind,
            Provider       = registration.Provider,
            Periodic       = registration.Periodic,
            ScheduleKind   = registration.ScheduleKind,
            CronExpression = registration.CronExpression,
            IntervalTicks  = registration.IntervalTicks,
            Retention      = registration.Retention,
            Definition = registration.Query is null
                ? null
                : JsonSerializer.Serialize(registration.Query, serializerOptions),
        };
    }

    private static QueryInsightRequest Materialize(string definition, string? name, JsonSerializerOptions serializerOptions) {
        return JsonSerializer.Deserialize<QueryInsightRequest>(definition, serializerOptions)
               ?? throw new InvalidOperationException($"Report '{name}' has an invalid expression definition.");
    }
}
