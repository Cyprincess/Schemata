using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Common.Errors;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Advisors;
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
        AddAuthentication<ListPushControlRequest, IReadOnlyList<PushSubscriptionInfo>>(services, _ => ResourceTarget.Collection(PushPolicies.List, subscriptionType));
        AddAuthentication<DeletePushControlRequest, Unit>(services, _ => ResourceTarget.Collection(PushPolicies.Delete, subscriptionType));
        AddAuthentication<SendPushControlRequest, ImmutableArray<TransportResult>>(services, _ => ResourceTarget.Collection(PushPolicies.Send, subscriptionType));
        return services;
    }

    internal static IServiceCollection AddPushAuthorization(IServiceCollection services, Type subscriptionType) {
        AddAuthorization<CreatePushControlRequest, PushSubscriptionInfo?>(services, subscriptionType);
        AddAuthorization<ListPushControlRequest, IReadOnlyList<PushSubscriptionInfo>>(services, subscriptionType);
        AddAuthorization<DeletePushControlRequest, Unit>(services, subscriptionType);
        AddAuthorization<SendPushControlRequest, ImmutableArray<TransportResult>>(services, subscriptionType);
        return services;
    }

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
        TEntity? entity,
        AccessContext<TRequest> context,
        ClaimsPrincipal? principal,
        CancellationToken ct = default
    ) => Task.FromResult(AccessDecision.Indeterminate);
}

internal sealed class PushControlAuthorizationAdvisor<TEntity, TRequest, TResponse>(
    IPermissionMatcher matcher,
    IPermissionResolver? resolver = null,
    IAccessProvider<TEntity, TRequest>? access = null
) : IRequestPipelineAdvisor<TRequest, TResponse>
    where TRequest : IRequest<TResponse>, IRequestPrincipal
{
    public int Order => SecurityOrders.Authorization;

    public async Task<TResponse> AdviseAsync(
        AdviceContext ctx,
        TRequest request,
        RequestHandlerContinuation<TResponse> next,
        CancellationToken ct = default
    ) {
        var policyPermission = PolicyFor(typeof(TRequest));
        var entity = typeof(TEntity);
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

    private string ResolvePermission(Type entity, string policyPermission) {
        if (resolver is null) {
            return policyPermission;
        }

        var resolved = resolver.Resolve(policyPermission, entity);
        return string.Equals(resolved, DefaultEntityPermission(entity, policyPermission), StringComparison.Ordinal)
            ? policyPermission
            : resolved;
    }

    private static string DefaultEntityPermission(Type entity, string operation) {
        return $"{ToKebabCase(entity.Name)}.{ToKebabCase(operation)}";
    }

    private static string ToKebabCase(string input) {
        var step1 = Regex.Replace(input, @"([\p{Lu}]+)([\p{Lu}][\p{Ll}])", "$1-$2");
        var step2 = Regex.Replace(step1, @"([\p{Ll}\d])([\p{Lu}])", "$1-$2");
        return Regex.Replace(step2, @"[-\s_]+", "-").ToLowerInvariant();
    }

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
