using Schemata.Abstractions.Errors;
using Schemata.Scheduling.Skeleton;

namespace Schemata.Scheduling.Foundation;

internal static class SchedulingLocalization
{
    static SchedulingLocalization() {
        LocalizedMessageFormatter.Register(SchedulingResources.ResourceManager);
    }

    internal static void EnsureRegistered() { }
}
