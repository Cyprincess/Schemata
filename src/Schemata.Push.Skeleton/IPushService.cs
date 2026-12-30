using System;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Push.Skeleton;

/// <summary>
///     Unified push notification service supporting immediate delivery, queued execution, and
///     future-scheduled delivery through one request pipeline.
/// </summary>
public interface IPushService
{
    /// <summary>Delivers <paramref name="notification" /> immediately in the current invocation.</summary>
    ValueTask<PushResult> SendAsync(PushNotification notification, CancellationToken ct = default);

    /// <summary>Submits <paramref name="notification" /> for immediate asynchronous execution via Scheduling when available.</summary>
    ValueTask<PushResult> EnqueueAsync(PushNotification notification, CancellationToken ct = default);

    /// <summary>Submits <paramref name="notification" /> for execution at <paramref name="at" /> via Scheduling when available.</summary>
    ValueTask<PushResult> ScheduleAsync(PushNotification notification, DateTimeOffset at, CancellationToken ct = default);
}
