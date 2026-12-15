using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common.Errors;
using static Schemata.Abstractions.SchemataConstants;
using Schemata.Resource.Skeleton.Advisors;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Default order constants for <see cref="AdviceDeleteFreshness{TEntity,TDetail}" />.
/// </summary>
public static class AdviceDeleteFreshness
{
    /// <summary>
    ///     Default order at <see cref="Orders.Base" />.
    /// </summary>
    public const int DefaultOrder = Orders.Base;
}

/// <summary>
///     Enforces optimistic concurrency for delete operations
///     per <seealso href="https://google.aip.dev/154">AIP-154: Resource freshness validation</seealso> by comparing the
///     request ETag with the entity's concurrency timestamp.
/// </summary>
/// <remarks>
///     <para>
///         The check fires whenever <see cref="DeleteRequest.Etag" /> is non-empty: any value that
///         differs from the entity's current weak tag — including strong-format or malformed tags —
///         raises <see cref="AbortedException" /> with the <c>CONCURRENCY_MISMATCH</c> reason.
///         Only an absent or whitespace tag opts out.
///     </para>
/// </remarks>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TDetail">The detail DTO type.</typeparam>
public sealed class AdviceDeleteFreshness<TEntity, TDetail> : IResourceDeleteAdvisor<TEntity, TDetail>
    where TEntity : class, ICanonicalName
    where TDetail : class, ICanonicalName
{
    #region IResourceDeleteAdvisor<TEntity,TDetail> Members

    public int Order => AdviceDeleteFreshness.DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext     ctx,
        DeleteRequest     request,
        TEntity           entity,
        ClaimsPrincipal?  principal,
        HandledResponse<DeleteResultBase<TDetail>> handled,
        CancellationToken ct = default
    ) {
        if (!FreshnessHelper.TryGetEntityTag(entity, out var expected)) {
            return Task.FromResult(AdviseResult.Continue);
        }

        var tag = request.Etag;

        if (string.IsNullOrWhiteSpace(tag)) {
            return Task.FromResult(AdviseResult.Continue);
        }

        if (tag != expected) {
            throw SchemataResourceErrors.Aborted<TEntity>(entity.CanonicalName);
        }

        return Task.FromResult(AdviseResult.Continue);
    }

    #endregion
}
