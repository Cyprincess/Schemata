using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Push.Skeleton.Advisors;

/// <summary>Observes each known target outcome, including targets that never entered a transport.</summary>
public interface IPushDeliveryObserver
{
    /// <summary>Observers with lower values run first.</summary>
    int Order { get; }

    /// <summary>Receives the final outcome and any retry disposition for this execution.</summary>
    ValueTask ObserveAsync(DeliveryOutcome outcome, CancellationToken ct = default);
}
