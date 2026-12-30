using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Errors;
using Schemata.Actor.Foundation.Features;
using Schemata.Actor.Scheduling.Runtime;
using Schemata.Actor.Skeleton;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Actor.Scheduling.Features;

/// <summary>
///     Registers the <see cref="IActorReminders" /> implementation and its backing
///     <see cref="ActorReminderJob{TJob}" />, satisfying <c>Schemata.Actor.Foundation</c>'s
///     <c>IActorContext.ScheduleAsync</c> once this bridge is installed.
/// </summary>
/// <remarks>Register this bridge and its scheduling services in each service boundary that owns reminders.</remarks>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
[DependsOn<SchemataActorFeature>]
[DependsOn<SchemataJsonSerializerFeature>]
public sealed class SchemataActorSchedulingFeature<TJob, TExecution> : FeatureBase
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    /// <summary>Default <see cref="FeatureBase.Priority" /> for the Actor.Scheduling feature.</summary>
    public const int DefaultPriority = SchemataActorFeature.DefaultPriority + 200_000;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        LocalizedMessageFormatter.Register(ActorResources.ResourceManager);
        services.TryAddSingleton<ActorReminderSlotLock>();
        services.TryAddSingleton<ActorReminderMessageRegistry>();
        services.TryAddScoped<IActorReminderDeliveryGuard, ActorReminderDeliveryGuard<TJob>>();
        services.TryAddScoped<IActorReminders, ActorReminders<TJob, TExecution>>();
        services.AddScheduledJob<ActorReminderJob<TJob>>();
    }
}
