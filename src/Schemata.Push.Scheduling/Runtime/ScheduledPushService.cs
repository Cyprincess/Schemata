using Schemata.Push.Scheduling.Handlers;
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Messaging.Skeleton;
using Schemata.Push.Scheduling.Commands;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Scheduling.Runtime;

/// <summary>
///     Default <see cref="IScheduledPushService" />. Forwards to <see cref="SchedulePushHandler" />
///     through <see cref="IRequestDispatcher" /> so scheduling availability is decided in the
///     scope that handles the submission.
/// </summary>
public sealed class ScheduledPushService(IRequestDispatcher dispatcher) : IScheduledPushService
{
    #region IScheduledPushService Members

    public ValueTask<PushSubmissionResult> ScheduleSendAsync(
        PushContext       context,
        DateTimeOffset?   at      = null,
        CancellationToken ct      = default
    ) => new(dispatcher.SendAsync<SchedulePushRequest, PushSubmissionResult>(new(context, at), ct));

    #endregion
}