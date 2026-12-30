using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Event.Skeleton;

/// <summary>
///     Side-effect hook for <see cref="IEventBus" /> and event consumption lifecycles. Observers
///     see <see cref="OnPublishedAsync" /> in DI order after publish-side advisors return
///     <c>Continue</c>, <see cref="OnDeliveredAsync" /> after broker confirmation, and
///     <see cref="OnConsumedAsync" /> in ascending <see cref="Order" /> after consumption settles.
/// </summary>
public interface IEventLifecycleObserver
{
    /// <summary>
    ///     Execution order for post-dispatch settlement callbacks (<see cref="OnDeliveredAsync" /> and
    ///     <see cref="OnConsumedAsync" />), sorted ascending with stable DI tie-breaking. Later
    ///     consumption observers see failures accumulated by earlier observers.
    ///     <see cref="OnPublishedAsync" /> executes in DI registration order.
    /// </summary>
    int Order => 0;

    /// <summary>
    ///     Fires after the publish-side advisor pipeline returns <c>Continue</c>
    ///     and before transport delivery begins.
    /// </summary>
    Task OnPublishedAsync(EventContext context, CancellationToken ct = default);

    /// <summary>
    ///     Fires after the broker confirms a durable publish.
    /// </summary>
    Task OnDeliveredAsync(EventContext context, CancellationToken ct = default) {
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Fires after consumption settles with <paramref name="result" /> (processed, ignored,
    ///     handled, rejected, or failed).
    /// </summary>
    Task OnConsumedAsync(EventContext context, EventConsumption result, CancellationToken ct = default);
}
