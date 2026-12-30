#nullable enable
using System;
using System.Threading.Tasks;
using Schemata.Actor.Skeleton;
using Schemata.Actor.Skeleton.Entities;

namespace Schemata.Actor.Foundation.Runtime;

internal sealed class ScopedActorSystem<TActor>(IActorSystem system, IServiceProvider invocation)
    : IActorSystem, IActorTurnLookup
    where TActor : SchemataActor, new()
{
    public Task<IActorRef> SpawnAsync(ActorId id, Props props) => system.SpawnAsync(id, props);

    public Task<IActorRef> GetAsync(ActorId id) => system.GetAsync(id);

    public bool IsCurrent(ActorId id, IServiceProvider scope) =>
        system is IActorTurnLookup lookup && lookup.IsCurrent(id, scope);

    public Task StopAsync(ActorId id) => system is InProcessActorSystem<TActor> runtime
        ? runtime.StopAsync(id, invocation)
        : system.StopAsync(id);
}
