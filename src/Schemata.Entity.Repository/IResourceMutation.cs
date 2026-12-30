using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;

namespace Schemata.Entity.Repository;

/// <summary>
///     The single owner boundary for all AIP resource-semantic writes. Every resource write — from the
///     standard resource handlers or from a domain owner — flows through this contract; the default
///     <see cref="ResourceMutation{TEntity}" /> implementation owns local transaction orchestration;
///     closed domain owners supply staging and isolation policy.
/// </summary>
/// <remarks>
///     When no unit of work is supplied the mutation owns the transaction: it resolves a fresh
///     transient repository, begins a unit of work, stages, commits, and disposes. When a unit of
///     work is passed the mutation joins it and only stages/enlists; commit, rollback, and disposal
///     belong to the outer owner.
/// </remarks>
/// <typeparam name="TEntity">The addressed resource entity.</typeparam>
public interface IResourceMutation<TEntity> where TEntity : class
{
    /// <summary>Specifies the isolation for a new unit of work that will stage this resource operation.</summary>
    IsolationLevel? GetIsolationLevel(Operations operation);

    /// <summary>
    ///     Runs the selected owner's pre-write checks for a create or update without staging writes,
    ///     starting a write transaction, or publishing outcomes. An owner can normalize the candidate
    ///     and should share any read-only checks with its live path.
    /// </summary>
    /// <remarks>The result reflects current state, not whether a subsequent write or commit will succeed.</remarks>
    /// <param name="entity">The resource to validate.</param>
    /// <param name="operation">The action intent: <see cref="Operations.Create" />, <see cref="Operations.Update" />, or <see cref="Operations.Undelete" />.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>The outcome of the pre-write advisor pipeline.</returns>
    Task<AdviseResult> ValidateAsync(TEntity entity, Operations operation, CancellationToken ct = default);

    /// <summary>
    ///     Creates the resource. Non-null entities only; null handling stays at store/manager adapter
    ///     boundaries.
    /// </summary>
    /// <param name="entity">The resource to create.</param>
    /// <param name="transaction">An optional outer unit of work to enlist in.</param>
    /// <param name="ct">A cancellation token.</param>
    Task<MutationResult> CreateAsync(TEntity entity, IUnitOfWork? transaction = null, CancellationToken ct = default);

    /// <summary>
    ///     Updates the resource. <paramref name="operation" /> carries the resource action intent and
    ///     accepts only <see cref="Operations.Update" /> or <see cref="Operations.Undelete" />.
    /// </summary>
    /// <param name="entity">The resource to update.</param>
    /// <param name="transaction">An optional outer unit of work to enlist in.</param>
    /// <param name="operation">The resource action intent.</param>
    /// <param name="ct">A cancellation token.</param>
    Task<MutationResult> UpdateAsync(
        TEntity           entity,
        IUnitOfWork?      transaction = null,
        Operations        operation   = Operations.Update,
        CancellationToken ct          = default
    );

    /// <summary>
    ///     Deletes the resource. <paramref name="operation" /> carries the resource action intent and
    ///     accepts only <see cref="Operations.Delete" />, <see cref="Operations.Expunge" />, or
    ///     <see cref="Operations.Purge" />; physical-delete intents pass
    ///     <see cref="MutationOptions.IgnoreSoftDelete" /> to the repository actually used by the
    ///     mutation.
    /// </summary>
    /// <param name="entity">The resource to delete.</param>
    /// <param name="transaction">An optional outer unit of work to enlist in.</param>
    /// <param name="operation">The resource action intent.</param>
    /// <param name="ct">A cancellation token.</param>
    Task<MutationResult> DeleteAsync(
        TEntity           entity,
        IUnitOfWork?      transaction = null,
        Operations        operation   = Operations.Delete,
        CancellationToken ct          = default
    );
}
