using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Expressions.Skeleton;

namespace Schemata.Expressions.Cel;

/// <summary>
///     CEL expression language registration extensions.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the CEL filter compiler, the pushdown planner, and the language's global
    ///     defaults under <see cref="CelLanguage.Name" />. A call without
    ///     <paramref name="configure" /> keeps already-registered defaults, so module enablement
    ///     never resets host configuration; a call with <paramref name="configure" /> updates them.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection" />.</param>
    /// <param name="configure">Configures the language's global defaults.</param>
    public static IServiceCollection AddCelExpressions(
        this IServiceCollection            services,
        Action<ExpressionLanguageOptions>? configure = null
    ) {
        services.TryAddKeyedSingleton<IExpressionCompiler, CelCompiler>(CelLanguage.Name);
        services.TryAddKeyedSingleton<IExpressionPushdownPlanner, CelPushdownPlanner>(CelLanguage.Name);
        services.TryAddKeyedSingleton<IExpressionReferenceProvider, CelReferenceProvider>(CelLanguage.Name);

        var options = services.AddOptions<ExpressionLanguageOptions>(CelLanguage.Name);
        if (configure is not null) {
            options.Configure(configure);
        }

        services.TryAddKeyedSingleton<ExpressionLanguageDescriptor>(CelLanguage.Name, static (sp, _) => {
            var settings = sp.GetRequiredService<IOptionsMonitor<ExpressionLanguageOptions>>().Get(CelLanguage.Name);
            return new(CelLanguage.Name, settings.Filtering, settings.MaxResidualScanRows, true);
        });

        return services;
    }
}
