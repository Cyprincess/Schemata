using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Core;

namespace Schemata.Scim;

internal static class ScimAuthorizationRegistration
{
    internal const string AuthenticationSchemeKey = "Scim:AuthenticationScheme";

    internal static IServiceCollection AddScimAuthentication(IServiceCollection services, SchemataOptions schemata) {
        services.AddSingleton(new ScimAuthenticationPolicy(schemata.Get<string>(AuthenticationSchemeKey)));
        return services;
    }

    internal static IServiceCollection AddScimAuthorization(IServiceCollection services) {
        services.TryAddSingleton<ScimAuthorizationPolicy>();
        return services;
    }
}

/// <summary>Marker policy enabling authentication enforcement on SCIM resource endpoints.</summary>
/// <param name="Scheme">Optional authentication scheme name; <c>null</c> uses the host default.</param>
public sealed record ScimAuthenticationPolicy(string? Scheme = null);

/// <summary>Marker policy enabling authorization enforcement on SCIM resource endpoints.</summary>
public sealed class ScimAuthorizationPolicy;

