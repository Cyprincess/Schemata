using System;
using Schemata.Push.CloudEvents;
using Schemata.Push.CloudEvents.Http.WebHooks;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Extension methods enabling the CloudEvents HTTP Web Hooks delivery binding.</summary>
public static class WebHooksBuilderExtensions
{
    /// <summary>Installs the CloudEvents HTTP Web Hooks binding under key <c>http-webhooks</c> (depends on plain HTTP).</summary>
    public static CloudEventsBuilder UseHttpWebHooks(this CloudEventsBuilder builder) {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddFeature<WebHooksFeature>();
        return builder;
    }
}
