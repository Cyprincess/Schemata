using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Push.Foundation.Builders;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Models;
using Schemata.Push.WebPush;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary><see cref="SchemataPushBuilder" /> extensions installing the Web Push provider.</summary>
public static class WebPushBuilderExtensions
{
    /// <summary>
    ///     Installs Web Push enrollment validation, the default lifetime, and a transport over
    ///     the shared egress-constrained <see cref="Schemata.Push.Foundation.PushHttpHandler" />.
    /// </summary>
    public static SchemataPushBuilder AddWebPush(this SchemataPushBuilder builder, Action<WebPushOptions> configure) {
        builder.Services.Configure(configure);
        return builder.AddWebPush();
    }

    /// <summary>
    ///     Installs the Web Push provider using <see cref="WebPushOptions" /> already configured on
    ///     the service collection.
    /// </summary>
    public static SchemataPushBuilder AddWebPush(this SchemataPushBuilder builder) {
        builder.Services.TryAddKeyedScoped<IPushLifetime, WebPushLifetime>(WebPushConstants.Provider);
        builder.Services.TryAddKeyedScoped<IPushRegistrationValidator, WebPushRegistrationValidator>(WebPushConstants.Provider);
        builder.AddTransport<WebPushTransport>(WebPushConstants.Provider);
        return builder;
    }
}
