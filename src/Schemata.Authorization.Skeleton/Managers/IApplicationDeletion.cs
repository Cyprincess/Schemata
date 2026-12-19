#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Entity.Repository;

namespace Schemata.Authorization.Skeleton.Managers;

/// <summary>Stages optional dependent cleanup when an application is deleted.</summary>
/// <typeparam name="TApplication">The configured application type.</typeparam>
public interface IApplicationDeletion<in TApplication> where TApplication : SchemataApplication
{
    /// <summary>Stages cleanup after the primary application write applies.</summary>
    /// <param name="application">The application being deleted.</param>
    /// <param name="transaction">The open unit of work.</param>
    /// <param name="ct">A cancellation token.</param>
    Task StageAsync(TApplication application, IUnitOfWork transaction, CancellationToken ct);
}
