using System;

namespace Schemata.Dispatch.Runtime;

internal sealed class InProcessRequestDispatcherScopeFactory : IRequestDispatcherScopeFactory
{
    public bool Matches(object hostDispatcher) => hostDispatcher is InProcessRequestDispatcher;

    public IRequestDispatcher Create(IServiceProvider scope) => new InProcessRequestDispatcher(scope);
}
