using System;
using Schemata.Push.CloudEvents;
using Schemata.Push.CloudEvents.Features;
using Schemata.Push.Foundation.Builders;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Extension methods adding the CloudEvents sender to a Push builder.</summary>
public static class CloudEventsBuilderExtensions
{
    /// <summary>Installs the CloudEvents transport and projection; select protocol bindings separately.</summary>
    public static CloudEventsBuilder AddCloudEvents(this SchemataPushBuilder builder) {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddTransport<CloudEventsTransport>(CloudEventsConstants.Provider);
        builder.AddFeature<CloudEventsFeature>();
        return new CloudEventsBuilder(builder);
    }
}
