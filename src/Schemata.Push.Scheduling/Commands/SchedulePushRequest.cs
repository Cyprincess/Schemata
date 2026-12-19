using System;
using Schemata.Messaging.Skeleton;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Scheduling.Commands;

/// <summary>Requests durable scheduling of a push dispatch.</summary>
/// <param name="Context">The dispatch context carrying the message and target.</param>
/// <param name="At">When the scheduled dispatch becomes due; <see langword="null"/> queues it as due now.</param>
public sealed record SchedulePushRequest(
    PushContext      Context,
    DateTimeOffset? At = null
) : ICommand<PushSubmissionResult>;
