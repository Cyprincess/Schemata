using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Core.Features;
using Schemata.Security.Skeleton;


namespace Schemata.Scim;

/// <summary>Fluent builder for configuring the shared SCIM protocol and security activation.</summary>
public sealed class SchemataScimBuilder : IResourceBuilder
{
    /// <summary>Initializes the SCIM builder bound to the given options and service collection.</summary>
    /// <param name="schemata">The <see cref="SchemataOptions" />.</param>
    /// <param name="services">The service collection receiving SCIM services.</param>
    public SchemataScimBuilder(SchemataOptions schemata, IServiceCollection services) {
        Schemata = schemata;
        Services = services;
        var registrations = Schemata.Get<Dictionary<IResourceBuilder, ResourceSecurityRegistration>>(nameof(ResourceSecurityRegistration)) ?? new();
        Schemata.Set(nameof(ResourceSecurityRegistration), registrations);
        registrations[this] = new(
            s => ScimAuthorizationRegistration.AddScimAuthentication(s, Schemata),
            s => ScimAuthorizationRegistration.AddScimAuthorization(s),
            scheme => Schemata.Set(ScimAuthorizationRegistration.AuthenticationSchemeKey, scheme));

    }

    /// <inheritdoc />
    public SchemataOptions Schemata { get; }

    /// <inheritdoc />
    public IServiceCollection Services { get; }

    /// <summary>Adds a feature to the Schemata configuration.</summary>
    /// <typeparam name="T">The <see cref="ISimpleFeature" /> type.</typeparam>
    public void AddFeature<T>()
        where T : ISimpleFeature {
        Schemata.AddFeature<T>();
    }
}
