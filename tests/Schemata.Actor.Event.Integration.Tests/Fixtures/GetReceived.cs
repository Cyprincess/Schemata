using Schemata.Dispatch;

namespace Schemata.Actor.Event.Integration.Tests.Fixtures;

public sealed record GetReceived : IRequest<IMessage?>;