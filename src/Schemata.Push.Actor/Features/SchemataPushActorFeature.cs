using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Actor.Foundation;
using Schemata.Abstractions;
using Schemata.Actor.Foundation.Features;
using Schemata.Actor.Foundation.Handlers;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Core;
using Schemata.Push.Skeleton;
using Schemata.Core.Features;
using Schemata.Dispatch;
using Schemata.Push.Actor.Handlers;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Features;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.Actor.Features;

/// <summary>Serializes repeated enrollments by address identity and revocations by subscription reference.</summary>
[DependsOn(typeof(SchemataPushFeature<>))]
[DependsOn<SchemataActorFeature>]
public sealed class SchemataPushActorFeature : FeatureBase
{
    /// <summary>Default <see cref="FeatureBase.Priority" /> for the Push.Actor feature.</summary>
    public const int DefaultPriority = SchemataPushFeature.DefaultPriority + 400_000;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        Register<AddPushSubscriptionRequest, SchemataPushSubscription?>(services);
        Register<RemovePushSubscriptionRequest, Unit>(services);

        new SchemataActorBuilder(schemata, services).Register<RequestDispatchingActor>(
            "push", PushConstants.Handlers.Default);
    }

    private static void Register<TRequest, TResult>(IServiceCollection services)
        where TRequest : class, IRequest<TResult>, ISubscriptionScoped {
        services.TryAddScoped<IActorRouting<TRequest>, PushActorRouting<TRequest>>();
        services.TryAddSingleton<IRequestRoute<TRequest, TResult>>(_ =>
            new ActorRequestRoute<TRequest, TResult>(PushConstants.Handlers.Default));
    }
}