using Schemata.Dispatch;

namespace Schemata.Actor.Scheduling.Integration.Tests.Fixtures;

public sealed record GetReceived : IRequest<ReminderPayload?>;