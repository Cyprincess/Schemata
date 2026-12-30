using System;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Actor.Skeleton;

/// <summary>
///     Controls idle retirement and shutdown of a hosted actor runtime. An actor system registered
///     as a host singleton can implement this contract on the same instance.
/// </summary>
public interface IActorSystemLifetime : IAsyncDisposable
{
    Task BeginShutdown();
    Task ShutdownAsync(CancellationToken cancellationToken);
    Task CollectIdleAsync(CancellationToken cancellationToken);
}
