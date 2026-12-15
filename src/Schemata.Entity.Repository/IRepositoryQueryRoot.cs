using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Entity.Repository;

/// <summary>Supplies an advisor-filtered root for composition with queries on the same provider context.</summary>
public interface IRepositoryQueryRoot<TEntity> where TEntity : class
{
    Task<IQueryable<TEntity>> GetQueryRootAsync(CancellationToken ct);
}
