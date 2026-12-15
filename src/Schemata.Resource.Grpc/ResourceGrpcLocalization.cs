using Schemata.Abstractions.Errors;
using Schemata.Resource.Skeleton;

namespace Schemata.Resource.Grpc;

internal static class ResourceGrpcLocalization
{
    static ResourceGrpcLocalization() {
        LocalizedMessageFormatter.Register(ResourceResources.ResourceManager);
    }

    internal static void EnsureRegistered() { }
}
