using System;

namespace Schemata.Messaging.Skeleton.Runtime;

/// <summary>
///     Reconstructs a transport-specific request dispatcher bound to a target
///     <see cref="IServiceProvider" /> scope.
/// </summary>
public interface IRequestDispatcherScopeFactory
{
    bool Matches(object hostDispatcher);

    object Create(IServiceProvider scopeServices);
}
