using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Entity.Repository;

namespace Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;

internal static class RepositoryEligibility
{
    internal static void MatchRows<TEntity>(this Mock<IRepository<TEntity>> repository, Func<IEnumerable<TEntity>> rows)
        where TEntity : class {
        repository.Setup(value => value.AnyAsync(It.IsAny<Func<IQueryable<TEntity>, IQueryable<TEntity>>>(),
                                                  It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<TEntity>, IQueryable<TEntity>> query, CancellationToken ct, QueryOptions _) => {
                      ct.ThrowIfCancellationRequested();
                      return ValueTask.FromResult(query(rows().AsQueryable()).Any());
                  });
    }
}
