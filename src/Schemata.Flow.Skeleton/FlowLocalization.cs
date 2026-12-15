using Schemata.Abstractions.Errors;

namespace Schemata.Flow.Skeleton;

internal static class FlowLocalization
{
    static FlowLocalization() {
        LocalizedMessageFormatter.Register(FlowResources.ResourceManager);
    }

    internal static void EnsureRegistered() { }
}
