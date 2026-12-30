#nullable enable

using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Resource.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Report.Foundation;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Definitions;
using Schemata.Report.Foundation.Handlers;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Foundation.Queries;
using Schemata.Report.Foundation.Snapshots;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Models;
using Schemata.Scheduling.Skeleton;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Extension methods registering the transport-neutral Report services.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the Report options, services, definition stores and generation job.
    ///     Rejects conflicting entity triples before installing any registrations for them.
    /// </summary>
    /// <typeparam name="TReport">Report entity type.</typeparam>
    /// <typeparam name="TSnapshot">Snapshot entity type.</typeparam>
    /// <typeparam name="TChunk">Snapshot chunk entity type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="schemata">The Schemata options bag recording the selected entity triple.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataReport<TReport, TSnapshot, TChunk>(
        this IServiceCollection services,
        SchemataOptions         schemata)
        where TReport : SchemataReport, new()
        where TSnapshot : SchemataReportSnapshot, new()
        where TChunk : SchemataReportSnapshotChunk, new() {
        ReportLocalization.EnsureRegistered();
        ValidateResourceName(typeof(TReport), "reports/{report}", "reports", "Report");
        ValidateResourceName(typeof(TSnapshot), "reports/{report}/snapshots/{snapshot}", "reports/{report}/snapshots", "Snapshot");
        ValidateResourceName(typeof(TChunk), "reports/{report}/snapshots/{snapshot}/chunks/{chunk}", "reports/{report}/snapshots/{snapshot}/chunks", "Chunk");

        var registration = ReportRegistration.Select(schemata, typeof(TReport), typeof(TSnapshot), typeof(TChunk));
        if (services.Any(descriptor => !descriptor.IsKeyedService
                                   && ReferenceEquals(descriptor.ImplementationInstance, registration))) {
            return services;
        }

        services.AddDataProtection();
        services.AddDispatch();
        services.AddRequestContract<ResourceMethodRequest<TReport, RunReportRequest, ReportResult>, ReportResult>(ReportConstants.Contracts.Run);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRequestContractContributor, ReportContractContributor<TReport>>());
        services.TryAddScoped<
            IRequestCodec<ResourceMethodRequest<TReport, RunReportRequest, ReportResult>, ReportResult>,
            RunReportMethodRequestCodec<TReport>>();
        services.TryAddScoped<GenerateReportMethodRequestCodec<TReport>>();
        services.TryAddScoped<IRequestCodec<ResourceMethodRequest<TReport, GenerateReportRequest, Operation>, Operation>>(sp =>
            sp.GetKeyedService<IRequestCodec<ResourceMethodRequest<TReport, GenerateReportRequest, Operation>, Operation>>(ResourceConstants.Handlers.Default)
            ?? sp.GetRequiredService<GenerateReportMethodRequestCodec<TReport>>());
        AddReportExecution<TReport, TSnapshot, TChunk>(services, registration);

        services.Configure<SchemataReportOptions>(_ => { });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IReportDefinitionSource, ConfigurationReportDefinitionStore>());
        services.TryAddSingleton<DatabaseReportDefinitionStore<TReport>>();
        services.AddSingleton<IReportMutationSource<TReport>>(sp => sp.GetRequiredService<DatabaseReportDefinitionStore<TReport>>());
        services.AddSingleton<IReportDefinitionSource>(sp => sp.GetRequiredService<IReportMutationSource<TReport>>());
        services.TryAddSingleton<IReportDefinitionStore, CompositeReportDefinitionStore>();
        services.AddScheduledJob<ReportGenerationJob<TReport, TSnapshot, TChunk>>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IScheduledJobKeyResolver, ReportJobKeyResolver<TReport, TSnapshot, TChunk>>());

        return services;
    }

    /// <summary>
    ///     Registers the execution context, handlers, snapshot store, report service, writer and
    ///     retention enforcer for the selected entity types. The host owns the dispatcher, definition
    ///     stores and generation job.
    /// </summary>
    /// <typeparam name="TReport">Report entity type.</typeparam>
    /// <typeparam name="TSnapshot">Snapshot entity type.</typeparam>
    /// <typeparam name="TChunk">Snapshot chunk entity type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="registration">The selected entity triple recorded by the global registration.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddReportExecution<TReport, TSnapshot, TChunk>(
        this IServiceCollection services,
        ReportRegistration      registration)
        where TReport : SchemataReport, new()
        where TSnapshot : SchemataReportSnapshot, new()
        where TChunk : SchemataReportSnapshotChunk, new() {
        ReportLocalization.EnsureRegistered();
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(registration);
        registration.EnsureMatches(typeof(TReport), typeof(TSnapshot), typeof(TChunk));

        services.TryAddSingleton(registration);

        services.TryAddScoped<GenerateHandler<TReport, TSnapshot, TChunk>>();
        AddHandler<RunReportRequest, ReportResult, RunReportHandler<TReport, TSnapshot, TChunk>>(services);
        AddHandler<GenerateReportRequest, Operation, GenerateHandler<TReport, TSnapshot, TChunk>>(services);

        services.TryAddTransient<IRequestHandler<ResourceMethodRequest<TReport, RunReportRequest, ReportResult>, ReportResult>, ResourceMethodForwardHandler<TReport, RunReportRequest, ReportResult>>();
        services.TryAddScoped<ResourceMethodForwardHandler<TReport, GenerateReportRequest, Operation>>();
        services.TryAddScoped<IRequestHandler<ResourceMethodRequest<TReport, GenerateReportRequest, Operation>, Operation>>(sp =>
            sp.GetKeyedService<IRequestHandler<ResourceMethodRequest<TReport, GenerateReportRequest, Operation>, Operation>>(ResourceConstants.Handlers.Default)
            ?? sp.GetRequiredService<ResourceMethodForwardHandler<TReport, GenerateReportRequest, Operation>>());
        services.TryAddScoped<ReadSnapshotHandler<TSnapshot>>();
        AddHandler<ReadSnapshotRequest, ReadSnapshotResponse, ReadSnapshotHandler<TSnapshot>>(services);

        services.TryAddScoped<IReportSnapshotStore, DefaultReportSnapshotStore<TReport, TSnapshot, TChunk>>();
        services.TryAddScoped<IReportService, DefaultReportService<TReport, TSnapshot, TChunk>>();

        services.TryAddSingleton<ReportRetentionEnforcer<TSnapshot, TChunk>>();
        services.TryAddScoped<ReportSnapshotWriter<TReport, TSnapshot, TChunk>>();

        return services;
    }

    private static void AddHandler<TRequest, TResponse, THandler>(IServiceCollection services)
        where TRequest : IRequest<TResponse>
        where THandler : class, IRequestHandler<TRequest, TResponse> {
        services.TryAddKeyedScoped<IRequestHandler<TRequest, TResponse>, THandler>(
            ReportConstants.Handlers.Default);
        services.TryAddScoped<IRequestHandler<TRequest, TResponse>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<TRequest, TResponse>>(
                ReportConstants.Handlers.Default));
    }

    private static void ValidateResourceName(Type type, string pattern, string collectionPath, string singular) {
        var descriptor = ResourceNameDescriptor.ForType(type);
        if (descriptor.Pattern == pattern && descriptor.CollectionPath == collectionPath && descriptor.Singular == singular) {
            return;
        }

        throw new InvalidOperationException(
            $"Report entity '{type.FullName}' must re-declare [CanonicalName(\"{pattern}\")] to preserve its report resource collection and the '{singular}' resource identity."
        );
    }
}
