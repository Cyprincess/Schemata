using System;
using Schemata.Push.CloudEvents;
using Schemata.Push.CloudEvents.Nats;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Extension methods enabling the CloudEvents NATS Core JSON protocol binding.</summary>
public static class NatsBuilderExtensions
{
    /// <summary>Installs the CloudEvents NATS binding under key <c>nats</c>.</summary>
    public static CloudEventsBuilder UseNats(this CloudEventsBuilder builder) {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddFeature<NatsFeature>();
        return builder;
    }
}
