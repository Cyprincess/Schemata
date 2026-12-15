using Schemata.Abstractions.Errors;
using Schemata.Flow.Skeleton;

namespace Schemata.Flow.Scheduling;

internal static class FlowSchedulingLocalization
{
    static FlowSchedulingLocalization() {
        LocalizedMessageFormatter.Register(FlowResources.ResourceManager);
    }

    internal static void EnsureRegistered() { }
}
