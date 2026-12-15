using Schemata.Abstractions.Errors;
using Schemata.Authorization.Skeleton;

namespace Schemata.Authorization.Foundation;

internal static class AuthorizationLocalization
{
    static AuthorizationLocalization() {
        LocalizedMessageFormatter.Register(AuthorizationResources.ResourceManager);
    }

    internal static void EnsureRegistered() { }
}
