using System;

namespace Schemata.Actor.Skeleton;

/// <summary>Checks ownership of an actor turn without looking up or activating its mailbox.</summary>
public interface IActorTurnLookup
{
    /// <summary>Matches a turn bound to the target address and this system, including during graceful drain.</summary>
    bool IsCurrent(ActorId id, IServiceProvider invocation);
}
