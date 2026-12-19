using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Validation.Skeleton;
using Schemata.Validation.Skeleton.Advisors;

namespace Schemata.Entity.Repository.Advisors;

/// <summary>Order constants for <see cref="AdviceUpdateValidation{TEntity}" />.</summary>
public static class AdviceUpdateValidation
{
    /// <summary>
    ///     Default execution order: after <see cref="AdviceUpdateTimestamp{TEntity}" />
    ///     (100,000,000 + 10,000,000 = 110,000,000).
    /// </summary>
    public const int DefaultOrder = AdviceUpdateTimestamp.DefaultOrder + 10_000_000;
}

/// <summary>
///     Runs registered <see cref="IValidationAdvisor{TEntity}" /> advisors against the entity
///     before it is updated. Throws <see cref="ValidationException" /> if validation fails.
/// </summary>
/// <typeparam name="TEntity">The entity type being updated.</typeparam>
/// <remarks>
///     Skipped when the call passes <see cref="MutationOptions.IgnoreValidation" />.
/// </remarks>
public sealed class AdviceUpdateValidation<TEntity> : IRepositoryUpdateAdvisor<TEntity>
    where TEntity : class
{
    #region IRepositoryUpdateAdvisor<TEntity> Members

    public int Order => AdviceUpdateValidation.DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext        ctx,
        IRepository<TEntity> repository,
        TEntity              entity,
        MutationOptions      options,
        CancellationToken    ct
    ) {
        return options.IgnoreValidation
            ? Task.FromResult(AdviseResult.Continue)
            : ValidationHelper.ValidateAsync(ctx, entity, Operations.Update, ct);
    }

    #endregion
}
