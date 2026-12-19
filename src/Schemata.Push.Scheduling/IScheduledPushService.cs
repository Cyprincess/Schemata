using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Resource;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Scheduling;

/// <summary>
///     Submits a push for deferred execution. An available scheduler persists the dispatch;
///     when scheduling is unavailable this first submission sends immediately.
/// </summary>
public interface IScheduledPushService
{
    /// <summary>
    ///     Returns the pending <see cref="Operation" /> for scheduled work, or the immediate transport
    ///     outcomes when the invocation has no scheduler.
    /// </summary>
    /// <param name="context">The dispatch context.</param>
    /// <param name="at">An optional absolute time to run the dispatch; <see langword="null" /> queues it as due now.</param>
    /// <param name="ct">A cancellation token.</param>
    ValueTask<PushSubmissionResult> ScheduleSendAsync(
        PushContext       context,
        DateTimeOffset?   at = null,
        CancellationToken ct = default
    );
}
