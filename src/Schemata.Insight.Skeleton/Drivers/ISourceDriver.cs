using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Insight.Skeleton.Catalog;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton.Queries;

namespace Schemata.Insight.Skeleton.Drivers;

/// <summary>
///     Lowers a single-source plan subtree into a backend-native query and streams the result. A
///     driver enforces its own source-level access and row-level entitlement (it knows the concrete
///     row type), so Insight Foundation passes the request and principal rather than a pre-typed
///     entitlement expression. Custom drivers must honor <see cref="SubPlan.EnforceSecurity" /> and
///     skip both checks when it is <see langword="false" />.
/// </summary>
public interface ISourceDriver
{
    /// <summary>The driver name used in <see cref="SourceConfig.DriverName" /> and keyed registration.</summary>
    string Name { get; }

    /// <summary>The operators this driver can push.</summary>
    DriverCapabilities Capabilities { get; }

    /// <summary>
    ///     Executes the subtree and streams the filtered, projected rows. Apply
    ///     <see cref="SubPlan.Page" /> only after row entitlement and all filters and stages
    ///     can be honored for both the window and any reported total. Report application through
    ///     <see cref="ISourceResult.Page" />; otherwise return the complete result stream.
    /// </summary>
    /// <param name="subPlan">The single-source subtree to lower.</param>
    /// <param name="request">The originating request (for security context).</param>
    /// <param name="principal">The caller principal.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask<ISourceResult> ExecuteAsync(
        SubPlan           subPlan,
        QueryInsightRequest request,
        ClaimsPrincipal?  principal,
        CancellationToken ct = default);
}
