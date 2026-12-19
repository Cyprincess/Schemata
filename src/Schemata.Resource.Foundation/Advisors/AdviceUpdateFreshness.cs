using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Resource.Skeleton.Advisors;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Default order constants for <see cref="AdviceUpdateFreshness{TEntity,TRequest,TDetail}" />.
/// </summary>
public static class AdviceUpdateFreshness
{
    /// <summary>
    ///     Default order: chained after <see cref="AdviceUpdateSoftDeleted" /> so the
    ///     soft-delete guard rejects deleted entities before any concurrency comparison.
    /// </summary>
    public const int DefaultOrder = AdviceUpdateSoftDeleted.DefaultOrder + 10_000_000;
}

/// <summary>
///     Enforces optimistic concurrency for update operations
///     per <seealso href="https://google.aip.dev/154">AIP-154: Resource freshness validation</seealso> by comparing the
///     supplied ETag with the tag computed by the configured <see cref="IEntityTagProvider" />.
///     A mismatch raises <see cref="AbortedException" />.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TRequest">The request DTO type.</typeparam>
/// <typeparam name="TDetail">The detail DTO type.</typeparam>
public sealed class AdviceUpdateFreshness<TEntity, TRequest, TDetail> : IResourceUpdateAdvisor<TEntity, TRequest, TDetail>
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName
    where TDetail : class, ICanonicalName
{
    #region IResourceUpdateAdvisor<TEntity,TRequest,TDetail> Members

    public int Order => AdviceUpdateFreshness.DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext     ctx,
        TRequest          request,
        TEntity           entity,
        ClaimsPrincipal?  principal,
        HandledResponse<UpdateResultBase<TDetail>> handled,
        CancellationToken ct = default
    ) {
        FreshnessHelper.Validate(ctx, entity, (request as IFreshness)?.EntityTag);
        return Task.FromResult(AdviseResult.Continue);
    }

    #endregion
}
