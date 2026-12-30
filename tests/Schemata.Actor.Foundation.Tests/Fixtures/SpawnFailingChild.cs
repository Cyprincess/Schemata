using Schemata.Actor.Skeleton;
using Schemata.Dispatch;

namespace Schemata.Actor.Foundation.Tests.Fixtures;

public sealed record SpawnFailingChild : IRequest<IActorRef>;