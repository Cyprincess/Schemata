using Schemata.Abstractions.Errors;
using Schemata.Insight.Skeleton;

namespace Schemata.Insight.Foundation;

internal static class InsightLocalization
{
    static InsightLocalization() {
        LocalizedMessageFormatter.Register(InsightResources.ResourceManager);
    }

    internal static void EnsureRegistered() { }
}
