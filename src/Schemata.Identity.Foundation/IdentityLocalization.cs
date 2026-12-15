using Schemata.Abstractions.Errors;
using Schemata.Identity.Skeleton;

namespace Schemata.Identity.Foundation;

internal static class IdentityLocalization
{
    static IdentityLocalization() {
        LocalizedMessageFormatter.Register(IdentityResources.ResourceManager);
    }

    internal static void EnsureRegistered() { }
}
