using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Dispatch;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Foundation;

/// <summary>
///     Dispatcher-backed facade routing immediate, queued, and scheduled notification submissions
///     through one <see cref="SendPushRequest" /> command stamped with the host clock.
/// </summary>
public sealed class DefaultPushService(IRequestDispatcher dispatcher, TimeProvider? time = null) : IPushService
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    #region IPushService Members

    public ValueTask<PushResult> SendAsync(PushNotification notification, CancellationToken ct = default) {
        return SubmitAsync(notification, PushMode.Immediate, null, ct);
    }

    public ValueTask<PushResult> EnqueueAsync(PushNotification notification, CancellationToken ct = default) {
        return SubmitAsync(notification, PushMode.Queued, null, ct);
    }

    public ValueTask<PushResult> ScheduleAsync(PushNotification notification, DateTimeOffset at, CancellationToken ct = default) {
        return SubmitAsync(notification, PushMode.Scheduled, at, ct);
    }

    #endregion

    private ValueTask<PushResult> SubmitAsync(
        PushNotification notification,
        PushMode         mode,
        DateTimeOffset?  at,
        CancellationToken ct
    ) {
        ArgumentNullException.ThrowIfNull(notification);
        var request = new SendPushRequest(notification, mode, _time.GetUtcNow(), at);
        return new ValueTask<PushResult>(dispatcher.SendAsync<SendPushRequest, PushResult>(request, ct));
    }
}
