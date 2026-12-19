#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;

namespace Schemata.Identity.Skeleton.Managers;

/// <summary>Stages optional dependent cleanup after an Identity manager applies a deletion.</summary>
/// <typeparam name="TEntity">The configured user or role type.</typeparam>
public interface IIdentityDeletion<in TEntity>
{
    /// <summary>Stages cleanup in the same unit of work as the primary deletion.</summary>
    /// <param name="entity">The user or role being deleted.</param>
    /// <param name="transaction">The open unit of work.</param>
    /// <param name="ct">A cancellation token.</param>
    Task StageAsync(TEntity entity, IUnitOfWork transaction, CancellationToken ct);
}
