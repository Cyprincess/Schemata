using System;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Abstractions.Advisors;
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
    private readonly IServiceProvider     _services;

    /// <summary>Initializes the durable purge executor.</summary>
    /// <param name="repository">The repository of the purged resource.</param>
    /// <param name="services">The service provider for resolving expression compilers.</param>
    public PurgeJob(IRepository<TEntity> repository, IServiceProvider services) {
        _repository = repository;
        _services   = services;
    }

    #region IScheduledJob Members

    public async Task ExecuteAsync(JobContext context, AdviceContext advice, CancellationToken ct) {
        var serializerOptions = _services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var args = context.ArgsJson is { } json
            ? JsonSerializer.Deserialize<PurgeOperationArgs>(json, serializerOptions)
            : null;

        var filter = PurgeFilter.Compile<TEntity>(_services, args?.Filter, args?.Language);
        var result = await ExecuteAsync(filter, args?.Parent, args?.Force ?? false, ct);

        if (context.Execution is { } execution) {
            execution.Output = JsonSerializer.Serialize(result, serializerOptions);
        }
    }

    #endregion

    private async Task<PurgeResponse> ExecuteAsync(
        Expression<Func<TEntity, bool>>? filter,
        string?                          parent,
        bool                             force,
        CancellationToken                ct
    ) {
        var container  = new ResourceRequestContainer<TEntity>();
        ResourceIdentifiers.ApplyParent(container, parent);

        var options = new QueryOptions(IgnoreSoftDelete: true);

        var result = new PurgeResponse {
            PurgeCount = await _repository.LongCountAsync(Query, ct, options),
        };

        if (!force) {
            await foreach (var row in _repository.ListAsync(q => Query(q).Take(SampleLimit), ct, options)) {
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
            await using var scope = _services.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEntity>>();
            var mutation   = scope.ServiceProvider.GetRequiredService<IResourceMutation<TEntity>>();

            var page = await repository.ListAsync(q => {
                var query = Query(q);
                if (cursor is not null) {
                    query = query.Where(row => string.Compare(row.CanonicalName, cursor) > 0);
                }

                return query.OrderBy(row => row.CanonicalName).Take(PageSize);
            }, ct, options).ToListAsync(ct);
            if (page.Count == 0) {
                break;
            }

            cursor = page[^1].CanonicalName;
            await using var unit = repository.Begin(mutation.GetIsolationLevel(Operations.Purge));
            foreach (var row in page) {
                ct.ThrowIfCancellationRequested();
                await mutation.DeleteAsync(row, unit, Operations.Purge, ct);
            }

            await unit.CommitAsync(ct);
        }

        return result;

        IQueryable<TEntity> Query(IQueryable<TEntity> q) {
            var eligible = container.Query(q.Where(row => row.DeleteTime != null));
            return filter is null ? eligible : eligible.Where(filter);
        }
    }
}
