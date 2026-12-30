using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Dispatch;
using Schemata.Event.Skeleton;

namespace Schemata.Event.Foundation.Runtime;

/// <summary>Holder registering the explicit local <see cref="EventConsumptionScope" /> when configured.</summary>
internal sealed record LocalEventConsumptionScope(EventConsumptionScope Scope);

/// <summary>In-process <see cref="IEventTransport" /> delivering published events in the restored publication scope.</summary>
public sealed class InProcessEventTransport(
    EventConsumer          consumer,
    EventConsumptionScope? scope = null
) : IEventTransport
{
    private readonly EventConsumptionScope _scope = scope ?? EventConsumptionScope.LocalDefault;

    public Task PublishAsync(
        EventContext             context,
        MessageContext           message,
        IServiceProvider         services,
        EventPublishConfirmation confirmation,
        CancellationToken        ct = default
    ) {
        return consumer.ConsumeAsync(context, _scope, services, ct);
    }
}
