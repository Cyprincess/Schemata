using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Security.Skeleton;

namespace Schemata.Quota.Foundation;

/// <summary>Fluent builder for Quota accounting options and security activation.</summary>
public sealed class SchemataQuotaBuilder : IResourceBuilder
{
    /// <summary>Initializes the Quota builder bound to the given options and service collection.</summary>
    /// <param name="options">The <see cref="SchemataOptions" />.</param>
    /// <param name="services">The service collection receiving Quota services.</param>
    public SchemataQuotaBuilder(SchemataOptions options, IServiceCollection services) {
        Schemata = options;
        Services = services;
        var registrations = Schemata.Get<Dictionary<IResourceBuilder, ResourceSecurityRegistration>>(nameof(ResourceSecurityRegistration)) ?? new();
        Schemata.Set(nameof(ResourceSecurityRegistration), registrations);
        registrations[this] = new(
            s => QuotaAuthorizationRegistration.AddQuotaAuthentication(s),
            s => QuotaAuthorizationRegistration.AddQuotaAuthorization(s),
            scheme => Schemata.Set(QuotaAuthorizationRegistration.AuthenticationSchemeKey, scheme));
    }

    /// <inheritdoc />
    public SchemataOptions Schemata { get; }

    /// <summary>The <see cref="SchemataOptions" />.</summary>
    public SchemataOptions Options => Schemata;

    /// <inheritdoc />
    public IServiceCollection Services { get; }
}

