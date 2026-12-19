using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Validation.Skeleton;
using Schemata.Validation.Skeleton.Advisors;

namespace Schemata.Entity.Repository.Advisors;

/// <summary>Order constants for <see cref="AdviceAddValidation{TEntity}" />.</summary>
public static class AdviceAddValidation
{
    /// <summary>
    ///     Default execution order: 130,000,000.
    /// </summary>
    public const int DefaultOrder = AdviceAddCanonicalName.DefaultOrder + 10_000_000;
}

/// <summary>
///     Runs registered <see cref="IValidationAdvisor{TEntity}" /> advisors against the entity
///     before it is added. Throws <see cref="ValidationException" /> if validation fails.
/// </summary>
/// <typeparam name="TEntity">The entity type being added.</typeparam>
/// <remarks>
///     Skipped when the call passes <see cref="MutationOptions.IgnoreValidation" />.
/// </remarks>
public sealed class AdviceAddValidation<TEntity> : IRepositoryAddAdvisor<TEntity>
    where TEntity : class
{
    #region IRepositoryAddAdvisor<TEntity> Members

    public int Order => AdviceAddValidation.DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext        ctx,
        IRepository<TEntity> repository,
        TEntity              entity,
        MutationOptions      options,
        CancellationToken    ct
    ) {
        return options.IgnoreValidation
            ? Task.FromResult(AdviseResult.Continue)
            : ValidationHelper.ValidateAsync(ctx, entity, Operations.Create, ct);
    }

    #endregion
}
