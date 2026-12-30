using System;

namespace Schemata.Dispatch.Runtime;

/// <summary>
///     Reconstructs a transport-specific request dispatcher bound to a target
///     <see cref="IServiceProvider" /> scope.
/// </summary>
public interface IRequestDispatcherScopeFactory
{
    bool Matches(object hostDispatcher);

    IRequestDispatcher Create(IServiceProvider scope);
}
