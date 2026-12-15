using System;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Messaging.Skeleton.Runtime;

namespace Schemata.Messaging.RabbitMq.Runtime;

internal sealed class RabbitMqRequestDispatcherScopeFactory : IRequestDispatcherScopeFactory
{
    public bool Matches(object hostDispatcher) => hostDispatcher is RabbitMqRequestDispatcher;

    public object Create(IServiceProvider scopeServices) =>
        new RabbitMqRequestDispatcher(
            scopeServices.GetRequiredService<RabbitMqRequestTransport>(),
            scopeServices);
}
