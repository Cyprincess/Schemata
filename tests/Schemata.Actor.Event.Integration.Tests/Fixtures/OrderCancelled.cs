using Schemata.Event.Skeleton;

namespace Schemata.Actor.Event.Integration.Tests.Fixtures;

public sealed record OrderCancelled(string OrderId) : IEvent;