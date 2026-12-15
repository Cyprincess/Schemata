using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Event.Skeleton;

/// <summary>
///     Side-effect hook for <see cref="IEventBus" /> implementations. Observers
///     see the dispatch context after publish-side advisors return
///     <c>Continue</c> and again after handler dispatch settles.
/// </summary>
public interface IEventLifecycleObserver
{
    /// <summary>
    ///     Execution order for post-dispatch settlement callbacks (<see cref="OnDeliveredAsync" /> and
    ///     <see cref="OnConsumedAsync" />), sorted ascending so lower values run first and audit
    ///     observers at <see cref="Schemata.Abstractions.SchemataConstants.Orders.Max" /> record the
    ///     final outcome after custom observers. <see cref="OnPublishedAsync" /> executes in DI
    ///     registration order so initial audit recording (<see cref="EventContext.Record" />) remains
    ///     available to subsequent publish observers.
    /// </summary>
    int Order => 0;

    /// <summary>
    ///     Fires after the publish-side advisor pipeline returns <c>Continue</c>
    ///     and before handler dispatch begins.
    /// </summary>
    Task OnPublishedAsync(EventContext context, CancellationToken ct = default);

    /// <summary>
    ///     Fires after the broker confirms a durable publish.
    /// </summary>
    Task OnDeliveredAsync(EventContext context, CancellationToken ct = default) {
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Fires after handler dispatch settles (success, failure, or
    ///     short-circuit). <see cref="EventContext.Result" /> or
    ///     <see cref="EventContext.Exception" /> reflects the outcome.
    /// </summary>
    Task OnConsumedAsync(EventContext context, CancellationToken ct = default);
}
