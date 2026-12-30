using System;
using System.Threading.Tasks;

namespace Schemata.Actor.Skeleton;

/// <summary>Lets a reference identify whether an invocation is already in its target turn.</summary>
public interface IActorTurnTarget
{
    /// <summary>Checks for the same runtime and address in the invocation scope.</summary>
    ValueTask<bool> IsCurrentAsync(IServiceProvider invocation);
}
