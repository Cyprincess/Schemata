using Schemata.Abstractions.Errors;

namespace Schemata.Identity.Skeleton;

internal static class IdentitySkeletonLocalization
{
    static IdentitySkeletonLocalization() {
        LocalizedMessageFormatter.Register(IdentityResources.ResourceManager);
    }

    internal static void EnsureRegistered() { }
}
