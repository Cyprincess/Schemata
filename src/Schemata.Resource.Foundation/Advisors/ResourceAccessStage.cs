using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Common;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Security.Skeleton;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Owns the shared instance and missing-target policy for standard and custom operations.
///     Installed keyed by <see cref="Type" /> of the entity when authorization is activated for
///     that entity, so callers probe installation with a keyed resolve.
/// </summary>
internal sealed class ResourceAccessStage(IServiceProvider services)
{
    internal static async Task ApplyEntitlementAsync<TEntity, TRequest>(
        IEntitlementProvider<TEntity, TRequest> entitlement, ResourceRequestContainer<TEntity> container,
        string operation, TRequest request, ClaimsPrincipal? principal, CancellationToken ct
    ) where TEntity : class, ICanonicalName {
        var expression = await entitlement.GenerateEntitlementExpressionAsync(
            new() { Operation = operation, Request = request }, principal, ct);
        container.ApplyWhere(expression);
    }

    internal static Task EnsureInstanceAsync<TEntity, TRequest>(
        IAccessProvider<TEntity, TRequest> access, IPermissionResolver permissions, TEntity entity,
        string operation, TRequest request, ClaimsPrincipal? principal, CancellationToken ct
    ) where TEntity : class, ICanonicalName {
        return AnonymousAccess.IsAnonymous<TEntity>(operation)
            ? Task.CompletedTask
            : AuthorizeHelper.EnsureAsync(access, permissions, entity,
                new() { Operation = operation, Request = request, Stage = AccessStage.Instance, Name = entity.CanonicalName },
                entity.CanonicalName ?? string.Empty, principal, ct);
    }

    internal static async Task EnsureReplayAsync<TEntity, TRequest>(
        IServiceProvider current, string operation, string? name, TRequest request, ClaimsPrincipal? principal,
        CancellationToken ct, Action<TRequest>? beforeInstance = null
    ) where TEntity : class, ICanonicalName {
        if (current.GetKeyedService<ResourceAccessStage>(typeof(TEntity)) is not { } access) {
            return;
        }

        var container = new ResourceRequestContainer<TEntity>();
        ResourceIdentifiers.Apply(container, name);
        await ApplyEntitlementAsync(current.GetRequiredService<IEntitlementProvider<TEntity, TRequest>>(),
            container, operation, request, principal, ct);
        var entity = await current.GetRequiredService<IRepository<TEntity>>().SingleOrDefaultAsync(
            q => container.Query(q), ct, new QueryOptions(IgnoreSoftDelete: true));
        if (entity is null) {
            if (!AnonymousAccess.IsAnonymous<TEntity>(operation)) {
                await access.FinalizeMissingAsync<TEntity, TRequest>(operation, request, name, principal, ct);
            }
            throw SchemataResourceErrors.NotFound<TEntity>(name);
        }

        beforeInstance?.Invoke(request);
        await EnsureInstanceAsync(current.GetRequiredService<IAccessProvider<TEntity, TRequest>>(),
            current.GetRequiredService<IPermissionResolver>(), entity, operation, request, principal, ct);
    }

    internal Task FinalizeMissingAsync<TEntity, TRequest>(string operation, TRequest request, string? name,
        ClaimsPrincipal? principal, CancellationToken ct) where TEntity : class, ICanonicalName {
        var access = services.GetRequiredService<IAccessProvider<TEntity, TRequest>>();
        var resolver = services.GetRequiredService<IPermissionResolver>();
        return AuthorizeHelper.FinalizeMissingAsync<TEntity, TRequest>(access, resolver, operation, request, name, principal, ct);
    }
}
