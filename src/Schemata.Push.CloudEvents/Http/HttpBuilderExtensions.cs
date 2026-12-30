using System;
using Schemata.Push.CloudEvents;
using Schemata.Push.CloudEvents.Http;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Extension methods enabling the plain CloudEvents HTTP protocol binding.</summary>
public static class HttpBuilderExtensions
{
    /// <summary>Installs the plain CloudEvents HTTP binding (<c>http</c>) without adding Web Hooks or broker clients.</summary>
    public static CloudEventsBuilder UseHttp(this CloudEventsBuilder builder) {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddFeature<HttpFeature>();
        return builder;
    }
}
