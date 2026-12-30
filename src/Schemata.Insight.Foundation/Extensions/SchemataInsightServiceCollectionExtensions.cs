using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Insight.Foundation;
using Schemata.Insight.Foundation.Catalog;
using Schemata.Insight.Foundation.Execution;
using Schemata.Insight.Foundation.Handlers;
using Schemata.Insight.Foundation.Planning;
using Schemata.Insight.Skeleton;
using Schemata.Insight.Skeleton.Catalog;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Insight.Skeleton.Models;
using Schemata.Dispatch;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Extension methods registering the Insight federated-query runtime.</summary>
public static class SchemataInsightServiceCollectionExtensions
{
    /// <summary>Registers the source catalog, planning and execution pipeline, facade, and request handler.</summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataInsight(this IServiceCollection services) {
        InsightLocalization.EnsureRegistered();
        services.AddDataProtection();

        services.AddOptions<SchemataInsightOptions>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IInsightSourceCatalog, InMemoryInsightSourceCatalog>());

        services.AddDispatch();
        services.AddRequestContract<QueryInsightRequest, QueryInsightResponse>(InsightConstants.Contracts.Query);
        services.TryAddScoped<IRequestCodec<QueryInsightRequest, QueryInsightResponse>, QueryInsightRequestCodec>();
        AddInsightExecution(services);

        return services;
    }

    /// <summary>
    ///     Registers Insight planning, execution, facade and request handlers. The host owns the
    ///     dispatcher, source catalog, options and data protection.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddInsightExecution(this IServiceCollection services) {
        InsightLocalization.EnsureRegistered();

        services.TryAddSingleton<InsightPlanBuilder>();
        services.TryAddSingleton<LocalPipelineExecutor>();

        // Scoped, not singleton: PlanExecutor.OpenSourceAsync resolves IInsightSourceAdvisor from its
        // captured IServiceProvider, and DefaultInsightService resolves IRequestDispatcher directly
        // from the active call scope so caller-scoped context and cancellation stay bound to that scope.
        services.TryAddScoped<PlanExecutor>();
        services.TryAddScoped<IInsightService, DefaultInsightService>();

        services.TryAddKeyedTransient<
            IRequestHandler<QueryInsightRequest, QueryInsightResponse>,
            DefaultQueryInsightHandler>(InsightConstants.Handlers.Default);
        services.TryAddTransient<IRequestHandler<QueryInsightRequest, QueryInsightResponse>>(provider =>
            provider.GetRequiredKeyedService<IRequestHandler<QueryInsightRequest, QueryInsightResponse>>(
                InsightConstants.Handlers.Default));

        return services;
    }
}
