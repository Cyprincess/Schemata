using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Errors;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Event.Foundation.Builders;
using Schemata.Event.Foundation.Features;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Flow.Event.Events;
using Schemata.Flow.Event.Handlers;
using Schemata.Flow.Event.Runtime;
using Schemata.Flow.Foundation.Features;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Runtime;

namespace Schemata.Flow.Event.Features;

/// <summary>Bridges BPMN message and signal catches to the event bus.</summary>
[DependsOn<SchemataFlowFeature>]
[DependsOn<SchemataEventFeature>]
public sealed class SchemataFlowEventFeature : FeatureBase
{
    /// <summary>Default <see cref="FeatureBase.Priority"/> for the Flow.Event feature.</summary>
    public const int DefaultPriority = SchemataFlowFeature.DefaultPriority + 500_000;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        LocalizedMessageFormatter.Register(FlowResources.ResourceManager);
        new EventBuilder(services).UseRepositorySubscriptions();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IFlowCatchHandler, FlowEventCatchHandler>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IProcessLifecycleObserver, ProcessEventLifecycleObserver>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IEventHandler<IEvent>, FlowEventHandler>());

        services.Configure<EventTypeRegistryConfiguration>(options => {
            options.Registrations.Add((typeof(ProcessStartedEvent), FlowConstants.Events.ProcessStarted));
            options.Registrations.Add((typeof(ProcessCompletedEvent), FlowConstants.Events.ProcessCompleted));
            options.Registrations.Add((typeof(ProcessFailedEvent), FlowConstants.Events.ProcessFailed));
            options.Registrations.Add((typeof(TransitionMadeEvent), FlowConstants.Events.TransitionMade));
        });
    }
}
