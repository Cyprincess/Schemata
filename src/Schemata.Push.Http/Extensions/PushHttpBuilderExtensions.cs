using Schemata.Push.Foundation.Builders;
using Schemata.Push.Http.Features;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary><see cref="SchemataPushBuilder" /> extensions for the Push HTTP control plane.</summary>
public static class PushHttpBuilderExtensions
{
    /// <summary>Registers <see cref="SchemataPushHttpFeature" /> on the push builder.</summary>
    public static SchemataPushBuilder MapHttp(this SchemataPushBuilder builder) {
        builder.AddFeature<SchemataPushHttpFeature>();
        return builder;
    }
}
