using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Common.Errors;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Advisors;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Control;
using Schemata.Quota.Skeleton.Entities;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Advisors;

namespace Schemata.Quota.Foundation;

internal static class QuotaAuthorizationRegistration
{
    internal const string AuthenticationSchemeKey = "Quota:AuthenticationScheme";

    internal static IServiceCollection AddQuotaAuthentication(IServiceCollection services) {
        AddAuthentication<ReserveQuotaControlRequest, QuotaReservationView>(services, static _ => ResourceTarget.Collection(QuotaPolicies.Reserve, typeof(SchemataQuotaReservation)));
        AddAuthentication<CommitQuotaControlRequest, QuotaReservationView>(services, static request => ResourceTarget.Instance(QuotaPolicies.Commit, typeof(SchemataQuotaReservation), request.ReservationUid.ToString()));
        AddAuthentication<ReleaseQuotaControlRequest, QuotaReservationView>(services, static request => ResourceTarget.Instance(QuotaPolicies.Release, typeof(SchemataQuotaReservation), request.ReservationUid.ToString()));
        AddAuthentication<ListQuotaLedgerControlRequest, IReadOnlyList<SchemataQuotaLedgerEntry>>(services, static _ => ResourceTarget.Collection(QuotaPolicies.Ledger, typeof(SchemataQuotaLedgerEntry)));
        return services;
    }

    internal static IServiceCollection AddQuotaAuthorization(IServiceCollection services) {
        AddAuthorization<SchemataQuotaReservation, ReserveQuotaControlRequest, QuotaReservationView>(services);
        AddAuthorization<SchemataQuotaReservation, CommitQuotaControlRequest, QuotaReservationView>(services);
        AddAuthorization<SchemataQuotaReservation, ReleaseQuotaControlRequest, QuotaReservationView>(services);
        AddAuthorization<SchemataQuotaLedgerEntry, ListQuotaLedgerControlRequest, IReadOnlyList<SchemataQuotaLedgerEntry>>(services);
        return services;
    }

    private static void AddAuthentication<TRequest, TResponse>(IServiceCollection services, Func<TRequest, ResourceTarget> resolve)
        where TRequest : IRequest<TResponse>, IRequestPrincipal {
        services.TryAddScoped<Func<TRequest, ResourceTarget>>(_ => resolve);
        services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IRequestPipelineAdvisor<TRequest, TResponse>), typeof(AuthenticationPipelineAdvisor<TRequest, TResponse>)));
    }

    private static void AddAuthorization<TEntity, TRequest, TResponse>(IServiceCollection services)
        where TRequest : IRequest<TResponse>, IRequestPrincipal {
        services.TryAddScoped<IAccessProvider<TEntity, TRequest>, QuotaDefaultAccessProvider<TEntity, TRequest>>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped(
            typeof(IRequestPipelineAdvisor<TRequest, TResponse>),
            typeof(QuotaControlAuthorizationAdvisor<TEntity, TRequest, TResponse>)));
    }
}

internal sealed class QuotaDefaultAccessProvider<TEntity, TRequest> : IAccessProvider<TEntity, TRequest>
{
    public Task<AccessDecision> HasAccessAsync(
        TEntity? entity,
        AccessContext<TRequest> context,
        ClaimsPrincipal? principal,
        CancellationToken ct = default
    ) => Task.FromResult(AccessDecision.Indeterminate);
}

internal sealed class QuotaControlAuthorizationAdvisor<TEntity, TRequest, TResponse>(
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

        var name = NameFor(request);
        if (request.Principal?.Identities.Any(identity => identity.IsAuthenticated) != true) {
            throw Denied(entity, name, ResolvePermission(entity, policyPermission));
        }

        if (access is not null) {
            var decision = await access.HasAccessAsync(
                default,
                new() {
                    Operation = policyPermission,
                    Request   = request,
                    Stage     = AccessStage.Target,
                    Name      = name,
                },
                request.Principal,
                ct);
            if (decision == AccessDecision.Allowed) {
                return await next(ct);
            }

            if (decision == AccessDecision.Denied) {
                throw Denied(entity, name, ResolvePermission(entity, policyPermission));
            }
        }

        var permission = ResolvePermission(entity, policyPermission);
        if (matcher.IsMatch(request.Principal, permission)) {
            return await next(ct);
        }

        throw Denied(entity, name, permission);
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
        if (requestType == typeof(ReserveQuotaControlRequest)) return QuotaPolicies.Reserve;
        if (requestType == typeof(CommitQuotaControlRequest)) return QuotaPolicies.Commit;
        if (requestType == typeof(ReleaseQuotaControlRequest)) return QuotaPolicies.Release;
        if (requestType == typeof(ListQuotaLedgerControlRequest)) return QuotaPolicies.Ledger;
        throw new InvalidOperationException($"Unsupported Quota control request type '{requestType.FullName}'.");
    }

    private static string? NameFor(TRequest request) => request switch {
        CommitQuotaControlRequest commit => commit.ReservationUid.ToString(),
        ReleaseQuotaControlRequest release => release.ReservationUid.ToString(),
        _ => null,
    };

    private static Exception Denied(Type entity, string? name, string permission) {
        return SchemataResourceErrors.PermissionDenied(
            entity,
            name,
            description: string.Format(
                SchemataResourceErrors.PermissionDeniedTemplate,
                permission,
                name ?? entity.Name));
    }
}
