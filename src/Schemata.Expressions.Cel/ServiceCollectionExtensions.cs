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
    ///     defaults under <see cref="ExpressionLanguages.Cel" />. A call without
    ///     <paramref name="configure" /> keeps already-registered defaults, so module enablement
    ///     never resets host configuration; a call with <paramref name="configure" /> updates them.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection" />.</param>
    /// <param name="configure">Configures the language's global defaults.</param>
    public static IServiceCollection AddCelExpressions(
        this IServiceCollection            services,
        Action<ExpressionLanguageOptions>? configure = null
    ) {
        services.TryAddKeyedSingleton<IExpressionCompiler, CelCompiler>(ExpressionLanguages.Cel);
        services.TryAddKeyedSingleton<IExpressionPushdownPlanner, CelPushdownPlanner>(ExpressionLanguages.Cel);
        services.TryAddKeyedSingleton<IExpressionReferenceProvider, CelReferenceProvider>(ExpressionLanguages.Cel);

        var options = services.AddOptions<ExpressionLanguageOptions>(ExpressionLanguages.Cel);
        if (configure is not null) {
            options.Configure(configure);
        }

        services.TryAddKeyedSingleton<ExpressionLanguageDescriptor>(ExpressionLanguages.Cel, static (sp, _) => {
            var settings = sp.GetRequiredService<IOptionsMonitor<ExpressionLanguageOptions>>().Get(ExpressionLanguages.Cel);
            return new(ExpressionLanguages.Cel, settings.Filtering, settings.MaxResidualScanRows, true);
        });

        return services;
    }
}
