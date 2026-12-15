using Schemata.Abstractions.Errors;
using Schemata.Resource.Skeleton;

namespace Schemata.Resource.Foundation;

internal static class ResourceLocalization
{
    static ResourceLocalization() {
        LocalizedMessageFormatter.Register(ResourceResources.ResourceManager);
    }

    internal static void EnsureRegistered() { }
}
