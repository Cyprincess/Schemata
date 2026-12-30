using System;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Skeleton;

namespace Schemata.Resource.Foundation;

/// <summary>
///     Restart-durable executor for AIP-165 purge, dispatched as a scheduler job. The scheduler
///     rebuilds it from the persisted <see cref="PurgeOperationArgs" /> and runs it through the
///     standard execution pipeline, so a purge survives a host restart and is managed and observed
///     as an ordinary <c>operations/{operation}</c> long-running operation. The filter is recompiled
///     here from the persisted string.
/// </summary>
/// <typeparam name="TEntity">The soft-deletable resource entity type.</typeparam>
/// <seealso href="https://google.aip.dev/165">AIP-165: Purge</seealso>
public sealed class PurgeJob<TEntity> : IScheduledJob
    where TEntity : class, ICanonicalName, ISoftDelete
{
    private const int SampleLimit = 100;
    private const int PageSize = 100;

    private readonly IRepository<TEntity> _repository;

    /// <summary>Initializes the durable purge executor.</summary>
    /// <param name="repository">The repository of the purged resource.</param>
    public PurgeJob(IRepository<TEntity> repository) {
        _repository = repository;
    }

    #region IScheduledJob Members

    public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(parent);

        var services          = parent.ServiceProvider;
        var serializerOptions = services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var args = context.ArgsJson is { } json
            ? JsonSerializer.Deserialize<PurgeOperationArgs>(json, serializerOptions)
            : null;

        var predicate = PurgeFilter.Compile<TEntity>(services, args?.Filter, args?.Language);
        var result = await ExecuteAsync(services, predicate, args?.Parent, args?.Force ?? false, ct);

        if (context.Execution is { } execution) {
            execution.Output = JsonSerializer.Serialize(result, serializerOptions);
        }
    }

    #endregion

    private async Task<PurgeResponse> ExecuteAsync(
        IServiceProvider                 services,
        Expression<Func<TEntity, bool>>? predicate,
        string?                          parent,
        bool                             force,
        CancellationToken                ct
    ) {
        var container  = new ResourceRequestContainer<TEntity>();
        ResourceIdentifiers.ApplyParent(container, parent, allowReadAcross: false);

        var options = new QueryOptions(IgnoreSoftDelete: true, IgnoreCache: true);
        var filter = PurgeFilter.Prepare(_repository, predicate);

        var result = new PurgeResponse {
            PurgeCount = await _repository.LongCountAsync(q => Query(q, filter), ct, options),
        };

        if (!force) {
            await foreach (var row in _repository.ListAsync(q => Query(q, filter).Take(SampleLimit), ct, options)) {
                var item = row.CanonicalName;
                if (!string.IsNullOrWhiteSpace(item)) {
                    result.PurgeSample.Add(item);
                }
            }

            return result;
        }

        string? cursor = null;
        while (true) {
            ct.ThrowIfCancellationRequested();
            await using var scope = services.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEntity>>();
            var page = await repository.ListAsync(q => {
                var query = Query(q, filter);
                if (cursor is not null) {
                    query = query.Where(row => string.Compare(row.CanonicalName, cursor) > 0);
                }

                return query.OrderBy(row => row.CanonicalName).Take(PageSize);
            }, ct, options).ToListAsync(ct);
            if (page.Count == 0) {
                break;
            }

            cursor = page[^1].CanonicalName;
            var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<TEntity>>();
            await using var unit = repository.Begin(mutation.GetIsolationLevel(Operations.Purge));
            foreach (var row in page) {
                ct.ThrowIfCancellationRequested();
                await mutation.DeleteAsync(row, unit, Operations.Purge, ct);
            }

            await unit.CommitAsync(ct);
        }

        return result;

        IQueryable<TEntity> Query(IQueryable<TEntity> q, Expression<Func<TEntity, bool>>? prepared) {
            var eligible = container.Query(q.Where(row => row.DeleteTime != null));
            return prepared is null ? eligible : eligible.Where(prepared);
        }
    }
}
