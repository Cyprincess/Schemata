using Schemata.Core;
using Schemata.Scim;
using Schemata.Scim.Features;


// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Extension methods for activating the shared SCIM protocol feature.</summary>
public static class SchemataScimBuilderExtensions
{
    /// <summary>Adds <see cref="SchemataScimFeature" /> and returns a <see cref="SchemataScimBuilder" />.</summary>
    /// <param name="builder">The Schemata builder.</param>
    /// <returns>The SCIM builder for chaining.</returns>
    public static SchemataScimBuilder UseScim(this SchemataBuilder builder) {
        builder.AddFeature<SchemataScimFeature>();
        return new(builder.Options, builder.Services);
    }
}
