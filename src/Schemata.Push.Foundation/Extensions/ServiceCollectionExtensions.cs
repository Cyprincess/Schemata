using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Advisors;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Handlers;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Foundation.Linking;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Extension methods registering the Push runtime capability.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Registers Push facades, dispatcher capability, scheduled job registration, shared
    ///     egress HTTP client handler, and handlers closed on
    ///     <see cref="SchemataPushSubscription" />.
    /// </summary>
    public static IServiceCollection AddSchemataPush(this IServiceCollection services) {
        return services.AddSchemataPush<SchemataPushSubscription>();
    }

    /// <summary>
    ///     Registers Push facades, dispatcher capability, scheduled job registration, shared
    ///     egress HTTP client handler, and handlers closed on
    ///     <typeparamref name="TPushSubscription" />.
    /// </summary>
    public static IServiceCollection AddSchemataPush<TPushSubscription>(this IServiceCollection services)
        where TPushSubscription : SchemataPushSubscription, new() {
        services.AddDispatch();
        services.AddRequestContract<SendPushRequest, PushResult>(PushConstants.Contracts.Send);
        services.AddRequestContract<SendPushControlRequest, PushResult>(PushConstants.Contracts.SendControl);
        services.AddRequestContract<CreatePushControlRequest, PushSubscriptionInfo?>(PushConstants.Contracts.CreateControl);
        services.AddRequestContract<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(PushConstants.Contracts.ListControl);
        services.AddRequestContract<DeletePushControlRequest, Unit>(PushConstants.Contracts.DeleteControl);
        services.AddRequestContract<ChangePushSubscriptionControlRequest, PushSubscriptionInfo>(PushConstants.Contracts.ChangeSubscriptionControl);
        services.AddRequestContract<ChangePushMembershipRequest, PushSubscriptionInfo>(PushConstants.Contracts.ChangeMembership);
        services.AddRequestContract<AddPushSubscriptionRequest, SchemataPushSubscription?>(PushConstants.Contracts.AddSubscription);
        services.AddRequestContract<ChangePushSubscriptionRequest, PushSubscriptionInfo>(PushConstants.Contracts.ChangeSubscription);
        services.AddRequestContract<RemovePushSubscriptionRequest, Unit>(PushConstants.Contracts.RemoveSubscription);
        services.AddRequestContract<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>(PushConstants.Contracts.ListSubscriptions);
        services.AddRequestContract<ExistsPushSubscriptionQuery, bool>(PushConstants.Contracts.ExistsSubscription);

        services.TryAddScoped<IRequestCodec<SendPushRequest, PushResult>, SendPushRequestCodec>();
        services.TryAddScoped<IRequestCodec<SendPushControlRequest, PushResult>, SendPushControlRequestCodec>();
        services.TryAddScoped<IRequestCodec<CreatePushControlRequest, PushSubscriptionInfo?>, CreatePushControlRequestCodec>();
        services.TryAddScoped<IRequestCodec<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>, ListPushControlRequestCodec>();
        services.TryAddScoped<IRequestCodec<DeletePushControlRequest, Unit>, DeletePushControlRequestCodec>();
        services.TryAddScoped<IRequestCodec<ChangePushSubscriptionControlRequest, PushSubscriptionInfo>, ChangePushSubscriptionControlRequestCodec>();
        services.TryAddScoped<IRequestCodec<ChangePushMembershipRequest, PushSubscriptionInfo>, ChangePushMembershipRequestCodec>();
        services.TryAddScoped<IRequestCodec<AddPushSubscriptionRequest, SchemataPushSubscription?>, AddPushSubscriptionRequestCodec<TPushSubscription>>();
        services.TryAddScoped<IRequestCodec<ChangePushSubscriptionRequest, PushSubscriptionInfo>, ChangePushSubscriptionRequestCodec>();
        services.TryAddScoped<IRequestCodec<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>, GetPushSubscriptionsQueryCodec<TPushSubscription>>();

        services.TryAddSingleton(TimeProvider.System);
        services.AddDataProtection();
        services.AddOptions<PushSubscriptionOptions>();
        services.TryAddSingleton<PushBindingProtection>();
        services.TryAddScoped<PushRegistration>();
        services.TryAddScoped<PushSubscriptionScope<TPushSubscription>>();
        services.TryAddKeyedScoped<IOwnerResolver<TPushSubscription>>(SchemataOwnerOptions.OperationResolverKey,
            (sp, _) => sp.GetRequiredService<PushSubscriptionScope<TPushSubscription>>());
        services.AddSchemataLinkContributor<PushLinkContributor>();

        services.AddOptions<PushHttpOptions>();
        services.TryAddSingleton<PushDestinationPolicy>();
        services.AddHttpClient(PushConstants.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
                .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
                .ConfigurePrimaryHttpMessageHandler(sp => PushHttpHandler.CreatePrimaryHandler(
                    sp.GetRequiredService<PushDestinationPolicy>(),
                    sp.GetRequiredService<IOptions<PushHttpOptions>>().Value))
                .AddHttpMessageHandler(sp => new PushHttpHandler(
                    sp.GetRequiredService<PushDestinationPolicy>(),
                    sp.GetRequiredService<IOptions<PushHttpOptions>>()));

        services.AddScheduledJob<PushDispatchJob>();
        services.AddScheduledJob<VerifyPushSubscriptionJob>();
        services.TryAddScoped<PushVerificationScheduler>();
        services.TryAddScoped<PushVerification>();

        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            IRepositoryAddAdvisor<TPushSubscription>, AdviceAddPushBinding<TPushSubscription>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<
            IRepositoryUpdateAdvisor<TPushSubscription>, AdviceUpdatePushBinding<TPushSubscription>>());

        services.TryAddSingleton(_ => new PushProviderCatalog(services, typeof(TPushSubscription)));
        services.TryAddScoped<SubscriptionTargets<TPushSubscription>>();
        services.TryAddScoped<ISubscriptionTargets>(sp => sp.GetRequiredService<SubscriptionTargets<TPushSubscription>>());
        services.TryAddScoped(sp => {
            var targets = sp.GetRequiredService<SubscriptionTargets<TPushSubscription>>();
            var scope   = sp.GetRequiredService<PushSubscriptionScope<TPushSubscription>>();
            return new PushBindingStateStore(
                sp.GetRequiredService<PushBindingProtection>(),
                sp.GetRequiredService<PushRegistration>(),
                targets.WriteStateAsync,
                scope.ForOwnerAsync<object?>);
        });

        AddHandler<SendPushRequest, PushResult, SendPushHandler>(services);
        AddHandler<DeliverPushRequest, PushReport, DeliverPushHandler>(services);
        AddHandler<AddPushSubscriptionRequest, SchemataPushSubscription?, AddPushSubscriptionHandler<TPushSubscription>>(services);
        AddHandler<ChangePushSubscriptionRequest, PushSubscriptionInfo, ChangePushSubscriptionHandler<TPushSubscription>>(services);
        AddHandler<ChangePushMembershipRequest, PushSubscriptionInfo, ChangePushMembershipHandler<TPushSubscription>>(services);
        AddHandler<RemovePushSubscriptionRequest, Unit, RemovePushSubscriptionHandler<TPushSubscription>>(services);
        AddHandler<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>,
            GetPushSubscriptionsHandler<TPushSubscription>>(services);
        AddHandler<ExistsPushSubscriptionQuery, bool, ExistsPushSubscriptionHandler<TPushSubscription>>(services);

        services.TryAddScoped<PushControlHandler>();
        services.TryAddScoped<IRequestHandler<CreatePushControlRequest, PushSubscriptionInfo?>>(sp => sp.GetRequiredService<PushControlHandler>());
        services.TryAddScoped<IRequestHandler<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>>(sp => sp.GetRequiredService<PushControlHandler>());
        services.TryAddScoped<IRequestHandler<DeletePushControlRequest, Unit>>(sp => sp.GetRequiredService<PushControlHandler>());
        services.TryAddScoped<IRequestHandler<ChangePushSubscriptionControlRequest, PushSubscriptionInfo>>(sp => sp.GetRequiredService<PushControlHandler>());
        services.TryAddScoped<IRequestHandler<SendPushControlRequest, PushResult>>(sp => sp.GetRequiredService<PushControlHandler>());
        services.TryAddScoped<IPushOwnerResolver, DefaultPushOwnerResolver>();

        services.TryAddScoped<IPushService, DefaultPushService>();
        services.TryAddScoped<IPushSubscriptionManager, DefaultPushSubscriptionManager>();
        return services;
    }

    private static void AddHandler<TRequest, TResponse, THandler>(IServiceCollection services)
        where TRequest : IRequest<TResponse>
        where THandler : class, IRequestHandler<TRequest, TResponse> {
        services.TryAddKeyedScoped<IRequestHandler<TRequest, TResponse>, THandler>(
            PushConstants.Handlers.Default);
        services.TryAddScoped<IRequestHandler<TRequest, TResponse>>(sp =>
            sp.GetRequiredKeyedService<IRequestHandler<TRequest, TResponse>>(
                PushConstants.Handlers.Default));
    }
}
