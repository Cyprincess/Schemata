using Schemata.Abstractions.Errors;
using Schemata.Report.Skeleton;

namespace Schemata.Report.Foundation;

internal static class ReportLocalization
{
    static ReportLocalization() {
        LocalizedMessageFormatter.Register(ReportResources.ResourceManager);
    }

    internal static void EnsureRegistered() { }
}
