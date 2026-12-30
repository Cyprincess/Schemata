using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Common.Errors;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Models;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Advisors;

namespace Schemata.Push.Foundation;

internal static class PushAuthorizationRegistration
{
    internal const string AuthenticationSchemeKey = "Push:AuthenticationScheme";

    internal static IServiceCollection AddPushAuthentication(IServiceCollection services, Type subscriptionType) {
        AddAuthentication<CreatePushControlRequest, PushSubscriptionInfo?>(services, _ => ResourceTarget.Collection(PushPolicies.Create, subscriptionType));
        AddAuthentication<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(services, _ => ResourceTarget.Collection(PushPolicies.List, subscriptionType));
        AddAuthentication<DeletePushControlRequest, Unit>(services,
            request => ResourceTarget.Instance(PushPolicies.Delete, subscriptionType, request.Subscription));
        AddAuthentication<ChangePushSubscriptionControlRequest, PushSubscriptionInfo>(services,
            request => ResourceTarget.Instance(SubscriptionPermission(request.Change), subscriptionType, request.Input.Subscription));
        AddAuthentication<ChangePushMembershipRequest, PushSubscriptionInfo>(services,
            request => ResourceTarget.Instance(MembershipPermission(request.Change), subscriptionType, request.Subscription));
        AddAuthentication<SendPushControlRequest, PushResult>(services, _ => ResourceTarget.Collection(PushPolicies.Send, subscriptionType));
        return services;
    }

    internal static IServiceCollection AddPushAuthorization(IServiceCollection services, Type subscriptionType) {
        foreach (var operation in new[] {
            PushPolicies.Create, PushPolicies.List, PushPolicies.Delete, PushPolicies.Send,
            PushPolicies.Pause, PushPolicies.Resume, PushPolicies.Rotate, PushPolicies.Rebind,
            PushPolicies.JoinChannel, PushPolicies.LeaveChannel, PushPolicies.SubscribeTopic, PushPolicies.UnsubscribeTopic,
        }) {
            services.TryAddKeyedSingleton<string>((subscriptionType, operation), operation);
        }

        AddAuthorization<CreatePushControlRequest, PushSubscriptionInfo?>(services, subscriptionType);
        AddAuthorization<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(services, subscriptionType);
        AddAuthorization<DeletePushControlRequest, Unit>(services, subscriptionType);
        AddAuthorization<ChangePushSubscriptionControlRequest, PushSubscriptionInfo>(services, subscriptionType);
        AddAuthorization<ChangePushMembershipRequest, PushSubscriptionInfo>(services, subscriptionType);
        AddAuthorization<SendPushControlRequest, PushResult>(services, subscriptionType);
        return services;
    }

    internal static string SubscriptionPermission(SubscriptionChange change) => change switch {
        SubscriptionChange.Pause  => PushPolicies.Pause,
        SubscriptionChange.Resume => PushPolicies.Resume,
        SubscriptionChange.Rotate => PushPolicies.Rotate,
        SubscriptionChange.Rebind => PushPolicies.Rebind,
        _ => throw PushRegistration.Invalid("change"),
    };

    internal static string MembershipPermission(MembershipChange change) => change switch {
        MembershipChange.JoinChannel      => PushPolicies.JoinChannel,
        MembershipChange.LeaveChannel     => PushPolicies.LeaveChannel,
        MembershipChange.SubscribeTopic   => PushPolicies.SubscribeTopic,
        MembershipChange.UnsubscribeTopic => PushPolicies.UnsubscribeTopic,
        _ => throw PushRegistration.Invalid("change"),
    };

    private static void AddAuthentication<TRequest, TResponse>(IServiceCollection services, Func<TRequest, ResourceTarget> resolve)
        where TRequest : IRequest<TResponse>, IRequestPrincipal {
        services.TryAddScoped<Func<TRequest, ResourceTarget>>(_ => resolve);
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<TRequest, TResponse>), typeof(AuthenticationPipelineAdvisor<TRequest, TResponse>)));
    }

    private static void AddAuthorization<TRequest, TResponse>(IServiceCollection services, Type subscriptionType)
        where TRequest : IRequest<TResponse>, IRequestPrincipal {
        services.TryAddScoped(
            typeof(IAccessProvider<,>).MakeGenericType(subscriptionType, typeof(TRequest)),
            typeof(PushDefaultAccessProvider<,>).MakeGenericType(subscriptionType, typeof(TRequest)));
        services.TryAddEnumerable(ServiceDescriptor.Scoped(
            typeof(IRequestPipelineAdvisor<TRequest, TResponse>),
            typeof(PushControlAuthorizationAdvisor<,,>).MakeGenericType(subscriptionType, typeof(TRequest), typeof(TResponse))));
    }
}

internal sealed class PushDefaultAccessProvider<TEntity, TRequest> : IAccessProvider<TEntity, TRequest>
{
    public Task<AccessDecision> HasAccessAsync(
        TEntity?                entity,
        AccessContext<TRequest> context,
        ClaimsPrincipal?        principal,
        CancellationToken       ct = default
    ) => Task.FromResult(AccessDecision.Indeterminate);
}

internal sealed class PushControlAuthorizationAdvisor<TEntity, TRequest, TResponse>(
    IPermissionMatcher                 matcher,
    IPermissionResolver?               resolver = null,
    IAccessProvider<TEntity, TRequest>? access   = null
) : IRequestPipelineAdvisor<TRequest, TResponse>
    where TRequest : IRequest<TResponse>, IRequestPrincipal
{
    public int Order => SecurityOrders.Authorization;

    public async Task<TResponse> AdviseAsync(
        AdviceContext                        ctx,
        TRequest                             request,
        RequestHandlerContinuation<TResponse> next,
        CancellationToken                    ct = default
    ) {
        var policyPermission = request switch {
            ChangePushMembershipRequest membership => PushAuthorizationRegistration.MembershipPermission(membership.Change),
            ChangePushSubscriptionControlRequest subscription => PushAuthorizationRegistration.SubscriptionPermission(subscription.Change),
            _ => PolicyFor(typeof(TRequest)),
        };
        var entity           = typeof(TEntity);
        if (AnonymousAccess.IsAnonymous(entity, policyPermission)) {
            return await next(ct);
        }

        if (request.Principal?.Identities.Any(identity => identity.IsAuthenticated) != true) {
            throw Denied(entity, ResolvePermission(entity, policyPermission));
        }

        if (access is not null) {
            var decision = await access.HasAccessAsync(
                default,
                new() {
                    Operation = policyPermission,
                    Request   = request,
                    Stage     = AccessStage.Target,
                },
                request.Principal,
                ct);
            if (decision == AccessDecision.Allowed) {
                return await next(ct);
            }

            if (decision == AccessDecision.Denied) {
                throw Denied(entity, ResolvePermission(entity, policyPermission));
            }
        }

        var permission = ResolvePermission(entity, policyPermission);
        if (matcher.IsMatch(request.Principal, permission)) {
            return await next(ct);
        }

        throw Denied(entity, permission);
    }

    private string ResolvePermission(Type entity, string policyPermission) =>
        resolver is null ? policyPermission : resolver.Resolve(policyPermission, entity);

    private static string PolicyFor(Type requestType) {
        if (requestType == typeof(CreatePushControlRequest)) return PushPolicies.Create;
        if (requestType == typeof(ListPushControlRequest)) return PushPolicies.List;
        if (requestType == typeof(DeletePushControlRequest)) return PushPolicies.Delete;
        if (requestType == typeof(SendPushControlRequest)) return PushPolicies.Send;
        throw new InvalidOperationException($"Unsupported Push control request type '{requestType.FullName}'.");
    }

    private static Exception Denied(Type entity, string permission) {
        return SchemataResourceErrors.PermissionDenied(
            entity,
            null,
            description: string.Format(
                SchemataResourceErrors.PermissionDeniedTemplate,
                permission,
                entity.Name));
    }
}
