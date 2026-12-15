using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Expressions.Skeleton;

namespace Schemata.Expressions.Aip;

/// <summary>
///     AIP expression language registration extensions.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the AIP-160 filter compiler, the filter pushdown planner, and the language's
    ///     global defaults under <see cref="AipLanguage.Name" />. A call without
    ///     <paramref name="configure" /> keeps already-registered defaults, so module enablement
    ///     never resets host configuration; a call with <paramref name="configure" /> updates them.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection" />.</param>
    /// <param name="configure">Configures the language's global defaults.</param>
    public static IServiceCollection AddAipExpressions(
        this IServiceCollection            services,
        Action<ExpressionLanguageOptions>? configure = null
    ) {
        services.TryAddKeyedSingleton<IExpressionCompiler, AipCompiler>(AipLanguage.Name);
        services.TryAddKeyedSingleton<IExpressionPushdownPlanner, AipPushdownPlanner>(AipLanguage.Name);
        services.TryAddKeyedSingleton<IExpressionReferenceProvider, AipReferenceProvider>(AipLanguage.Name);

        var options = services.AddOptions<ExpressionLanguageOptions>(AipLanguage.Name);
        if (configure is not null) {
            options.Configure(configure);
        }

        services.TryAddKeyedSingleton<ExpressionLanguageDescriptor>(AipLanguage.Name, static (sp, _) => {
            var settings = sp.GetRequiredService<IOptionsMonitor<ExpressionLanguageOptions>>().Get(AipLanguage.Name);
            return new(AipLanguage.Name, settings.Filtering, settings.MaxResidualScanRows);
        });

        return services;
    }
}
