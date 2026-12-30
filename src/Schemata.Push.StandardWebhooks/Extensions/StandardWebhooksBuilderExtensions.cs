using System;
using Schemata.Push.Foundation.Builders;
using Schemata.Push.StandardWebhooks;
using Schemata.Push.StandardWebhooks.Features;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Extension methods adding the Standard Webhooks sender to a Push builder.</summary>
public static class StandardWebhooksBuilderExtensions
{
    /// <summary>
    ///     Installs the base Standard Webhooks sender feature on <paramref name="builder" /> and
    ///     returns a <see cref="StandardWebhooksBuilder" /> for enabling signing schemes, rotation,
    ///     JSON projection and WEV verification.
    /// </summary>
    public static StandardWebhooksBuilder AddStandardWebhooks(this SchemataPushBuilder builder) {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddTransport<StandardWebhookTransport>(StandardWebhookConstants.Provider);
        builder.AddFeature<StandardWebhooksFeature>();
        return new StandardWebhooksBuilder(builder);
    }
}
