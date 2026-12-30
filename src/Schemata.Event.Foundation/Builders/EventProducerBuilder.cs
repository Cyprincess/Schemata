using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;

namespace Schemata.Event.Foundation.Builders;

/// <summary>Fluent builder for the producer-side wiring of the event bus.</summary>
public sealed class EventProducerBuilder
{
    /// <summary>Initializes a new <see cref="EventProducerBuilder"/> over the supplied service collection.</summary>
    public EventProducerBuilder(IServiceCollection services) { Services = services; }

    /// <summary>The underlying service collection the builder writes to.</summary>
    public IServiceCollection Services { get; }

    /// <summary>Registers the unified <see cref="IEventBus"/> and in-process <see cref="IEventTransport"/>.</summary>
    public EventProducerBuilder UseInProcess() {
        Services.TryAddScoped<IEventBus, EventBus>();
        Services.TryAddScoped<IEventTransport>(sp => new InProcessEventTransport(
            sp.GetRequiredService<EventConsumer>(),
            sp.GetService<LocalEventConsumptionScope>()?.Scope));
        return this;
    }
}
