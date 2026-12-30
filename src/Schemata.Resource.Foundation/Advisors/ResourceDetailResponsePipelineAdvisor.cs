using System;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Security.Skeleton;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Shared detail response shaping: derives
///     <see cref="IChild.Parent" /> from the detail's own canonical name, then sets the
///     <see cref="IFreshness.EntityTag" /> through <see cref="IEntityTagProvider" />.
/// </summary>
public static class ResourceDetailResponsePipelineAdvisor
{
    /// <summary>
    ///     Default order: one slot above <see cref="SecurityOrders.ResponseFamily" /> so the detail wrap
    ///     sits behind the list wrap, and above <see cref="SecurityOrders.Idempotency" /> so a later
    ///     idempotency wrap commits the shaped payload.
    /// </summary>
    public const int DefaultOrder = SecurityOrders.ResponseFamily + 10_000_000;

    /// <summary>
    ///     Shapes one detail in place, deriving its parent and applying the configured ETag policy.
    /// </summary>
    /// <typeparam name="TEntity">The entity type behind the response.</typeparam>
    /// <typeparam name="TDetail">The detail DTO type carrying the response.</typeparam>
    /// <param name="ctx">The dispatch's advisor context.</param>
    /// <param name="detail">The mapped detail, or <see langword="null" /> when the response carries none.</param>
    public static void Shape<TEntity, TDetail>(AdviceContext ctx, TDetail? detail)
        where TEntity : class, ICanonicalName
        where TDetail : class, ICanonicalName {
        ShapeParent(detail, typeof(TEntity));
        ShapeTag<TEntity, TDetail>(ctx, detail, detail as IFreshness);
    }

    internal static void ShapeParent(ICanonicalName? detail, Type entity) {
        if (detail is IChild child) {
            child.Parent = ResourceNameDescriptor.ForType(entity).ParentOf(detail.CanonicalName);
        }
    }

    internal static void FillTag<TEntity, TDetail>(AdviceContext ctx, TDetail? detail)
        where TEntity : class, ICanonicalName
        where TDetail : class, ICanonicalName {
        if (detail is IFreshness { EntityTag: null } freshness) {
            ShapeTag<TEntity, TDetail>(ctx, detail, freshness);
        }
    }

    internal static void SetEntityTag<TEntity>(AdviceContext ctx, TEntity entity, ICanonicalName detail)
        where TEntity : class, ICanonicalName {
        if (detail is IFreshness freshness && ctx.ServiceProvider.GetService<IEntityTagProvider>() is { } tags) {
            freshness.EntityTag = tags.GetEntityTag<TEntity, TEntity>(entity, ctx);
        }
    }

    internal sealed class AuthoritativeGetResult<TDetail> : GetResultBase<TDetail>;

    internal sealed class AuthoritativeUpdateResult<TDetail> : UpdateResultBase<TDetail>;

    internal static void ShapeTag<TEntity, TSource>(AdviceContext ctx, TSource? source, IFreshness? freshness)
        where TEntity : class, ICanonicalName
        where TSource : class, ICanonicalName {
        if (freshness is null) {
            return;
        }

        var entityTags = ctx.ServiceProvider.GetService<IEntityTagProvider>();
        if (entityTags is null) {
            return;
        }

        var tag = entityTags.GetEntityTag<TEntity, TSource>(source, ctx);
        if (tag is not null) {
            freshness.EntityTag = tag;
        }
    }
}