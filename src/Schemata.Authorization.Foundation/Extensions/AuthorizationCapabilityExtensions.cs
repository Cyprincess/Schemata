using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Authorization.Skeleton;
using Schemata.Core;

namespace Schemata.Authorization.Foundation.Extensions;

internal static class AuthorizationCapabilityExtensions
{
    private const string RegistryKey = "Schemata.Authorization.CapabilityRegistry";

    internal static AuthorizationCapabilityRegistry GetOrAddAuthorizationCapabilities(
        this IServiceCollection services,
        SchemataOptions         schemata
    ) {
        var registry = schemata.Get<AuthorizationCapabilityRegistry>(RegistryKey);
        if (registry is null) {
            registry = new();
            schemata.Set(RegistryKey, registry);
        }

        services.TryAddSingleton(registry);
        return registry;
    }

    internal static void EnableCapability(
        this IServiceCollection services,
        SchemataOptions         schemata,
        string                  capability
    ) {
        services.GetOrAddAuthorizationCapabilities(schemata).Enable(capability);
    }
}
