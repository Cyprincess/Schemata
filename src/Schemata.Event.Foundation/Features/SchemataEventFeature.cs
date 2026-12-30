using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Dispatch;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;

namespace Schemata.Event.Foundation.Features;

/// <summary>Feature that wires the core event subsystem: dispatch scopes, type registry, and consumption.</summary>
[DependsOn<SchemataJsonSerializerFeature>]
public sealed class SchemataEventFeature : FeatureBase
{
    /// <summary>Default priority slot for the event feature.</summary>
    public const int DefaultPriority = SchemataConstants.Orders.Extension + 20_000_000;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        services.AddDispatch();
        services.AddOptions<EventTypeRegistryConfiguration>();
        services.TryAddSingleton<IEventTypeRegistry>(sp => EventTypeRegistryActivator.Build(sp.GetRequiredService<IOptions<EventTypeRegistryConfiguration>>()));
        services.TryAddSingleton<EventConsumer>();
    }
}
