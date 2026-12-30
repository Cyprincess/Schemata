using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Dispatch.Runtime;

namespace Schemata.Dispatch.RabbitMq.Runtime;

internal sealed class RabbitMqRequestDispatcherScopeFactory : IRequestDispatcherScopeFactory
{
    public bool Matches(object hostDispatcher) => hostDispatcher is RabbitMqRequestDispatcher;

    public IRequestDispatcher Create(IServiceProvider scope) =>
        new RabbitMqRequestDispatcher(
            scope,
            scope.GetRequiredService<RequestContracts>(),
            scope.GetRequiredService<IOptions<RabbitMqRequestOptions>>(),
            scope.GetService<TimeProvider>());
}
