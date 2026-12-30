using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Actor.Foundation;
using Schemata.Actor.Foundation.Features;
using Schemata.Actor.Foundation.Handlers;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Flow.Actor.Handlers;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Foundation.Features;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Models;
using Schemata.Dispatch;
using CompleteActivityRequest = Schemata.Flow.Foundation.Commands.CompleteActivityRequest;
using CorrelateMessageRequest = Schemata.Flow.Foundation.Commands.CorrelateMessageRequest;

namespace Schemata.Flow.Actor.Features;

/// <summary>Routes dispatched per-process writes to the process mailbox.</summary>
/// <remarks>The signal coordinator enters the route separately for each <see cref="DeliverSignalRequest" />.</remarks>
[DependsOn<SchemataFlowFeature>]
[DependsOn<SchemataActorFeature>]
public sealed class SchemataFlowActorFeature : FeatureBase
{
    /// <summary>Default <see cref="FeatureBase.Priority" /> for the Flow.Actor feature.</summary>
    public const int DefaultPriority = SchemataFlowFeature.DefaultPriority + 700_000;

    public override int Priority => DefaultPriority;

    public override void ConfigureServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    ) {
        Register<CompleteActivityRequest, ProcessSnapshot>(services);
        Register<CorrelateMessageRequest, ProcessSnapshot>(services);
        Register<RunEventRequest, ProcessSnapshot>(services);
        Register<RunTimerRequest, ProcessSnapshot>(services);
        Register<DeliverSignalRequest, SignalDeliveryResult>(services);
        Register<DeliverMatchedCatchRequest, SignalDeliveryResult>(services);
        Register<TerminateProcessRequest, ProcessSnapshot>(services);
        Register<CancelTokenRequest, ProcessSnapshot>(services);

        new SchemataActorBuilder(schemata, services).Register<RequestDispatchingActor>(
            "flow", FlowConstants.Handlers.Default);
    }

    private static void Register<TRequest, TResult>(IServiceCollection services)
        where TRequest : class, IRequest<TResult>, IProcessScoped {
        services.TryAddScoped<IActorRouting<TRequest>, FlowActorRouting<TRequest>>();
        services.TryAddSingleton<IRequestRoute<TRequest, TResult>>(_ =>
            new ActorRequestRoute<TRequest, TResult>(FlowConstants.Handlers.Default));
    }
}
