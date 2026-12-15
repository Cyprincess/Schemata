using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Abstractions.Exceptions;
using Schemata.Common.Errors;
using static Schemata.Abstractions.SchemataConstants;
using Schemata.Resource.Skeleton.Advisors;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Default order constants for <see cref="AdviceUpdateSoftDeleted{TEntity,TRequest,TDetail}" />.
/// </summary>
public static class AdviceUpdateSoftDeleted
{
    /// <summary>
    ///     Default order: chained after <see cref="AdviceApplyChildParent" /> so the
    ///     mode A parent field is in place before the soft-delete guard inspects the
    ///     entity, and before <see cref="AdviceUpdateFreshness{TEntity,TRequest,TDetail}" /> runs
    ///     the concurrency comparison.
    /// </summary>
    public const int DefaultOrder = AdviceApplyChildParent.DefaultOrder + 10_000_000;
}

/// <summary>
///     Rejects updates to soft-deleted entities
///     per <seealso href="https://google.aip.dev/164">AIP-164: Soft delete</seealso>: a resource marked
///     deleted must be restored before it can be mutated.
///     Throws <see cref="FailedPreconditionException" /> when the loaded entity carries a
///     <see cref="ISoftDelete.DeleteTime" />.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TRequest">The request DTO type.</typeparam>
/// <typeparam name="TDetail">The detail DTO type.</typeparam>
public sealed class AdviceUpdateSoftDeleted<TEntity, TRequest, TDetail> : IResourceUpdateAdvisor<TEntity, TRequest, TDetail>
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName
    where TDetail : class, ICanonicalName
{
    #region IResourceUpdateAdvisor<TEntity,TRequest,TDetail> Members

    public int Order => AdviceUpdateSoftDeleted.DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext     ctx,
        TRequest          request,
        TEntity           entity,
        ClaimsPrincipal?  principal,
        HandledResponse<UpdateResultBase<TDetail>> handled,
        CancellationToken ct = default
    ) {
        if (entity is ISoftDelete { DeleteTime: not null }) {
            throw SchemataResourceErrors.PreconditionFailed<TEntity>(
                entity.CanonicalName,
                PreconditionSubjects.SoftDeleted,
                "Resource is deleted and must be undeleted before it can be updated.");
        }

        return Task.FromResult(AdviseResult.Continue);
    }

    #endregion
}
