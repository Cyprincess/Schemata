using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Tenancy.Foundation.State;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Selects one native state branch from the services bound to each request.</summary>
public static class TenantStatePipelineExtensions
{
    /// <summary>
    ///     Inserts the selection middleware for the branch identified by <paramref name="key" />.
    ///     The current request services supply the fixed host or tenant provider, so each request
    ///     executes one native branch.
    /// </summary>
    /// <exception cref="InvalidOperationException">The branch is already wired on this application.</exception>
    public static IApplicationBuilder UseTenantStatePipeline(
        this IApplicationBuilder    app,
        object                      key,
        Action<IApplicationBuilder> configure
    ) {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(configure);

        var propertyKey = $"Schemata.Tenancy.StatePipeline.{key}";
        if (app.Properties.ContainsKey(propertyKey)) {
            throw new InvalidOperationException($"Schemata tenant state pipeline '{key}' is already wired on this application.");
        }

        app.Properties[propertyKey] = key;

        if (app.ApplicationServices.GetService<ITenantStatePipelineProvider>() is DefaultTenantStatePipelineProvider provider) {
            provider.Initialize(new Dictionary<string, object?>(app.Properties));
        }

        app.Use((HttpContext context, RequestDelegate next) => {
            var state = context.RequestServices.GetRequiredService<ITenantStatePipelineProvider>();

            return state.Get(key, configure, next)(context);
        });

        return app;
    }
}
