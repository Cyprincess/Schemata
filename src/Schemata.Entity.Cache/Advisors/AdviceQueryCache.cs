using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Caching.Skeleton;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Entity.Cache.Advisors;

/// <summary>Order constants for <see cref="AdviceQueryCache{TEntity,TResult,T}" />.</summary>
public static class AdviceQueryCache
{
    /// <summary>Default execution order.</summary>
    public const int DefaultOrder = Orders.Base;
}

/// <summary>
///     Returns cached results when a matching cache key exists, short-circuiting database execution.
/// </summary>
/// <typeparam name="TEntity">The root entity type being queried.</typeparam>
/// <typeparam name="TResult">The projected result type of the query.</typeparam>
/// <typeparam name="T">The scalar or aggregate return type.</typeparam>
/// <remarks>
///     <para>
///         Order: <see cref="SchemataConstants.Orders.Base" /> — runs first in the query advisor chain so a cache hit
///         short-circuits before any other build-query work.
///     </para>
///     <para>
///         Registered by
///         <see cref="Microsoft.AspNetCore.Builder.CacheRepositoryBuilderExtensions.UseQueryCache" />;
///         not auto-registered.
///     </para>
///     <para>Returns <see cref="AdviseResult.Handle" /> on cache hit, which prevents database execution.</para>
///     <para>Skipped when the query passes <see cref="QueryOptions.IgnoreCache" />.</para>
/// </remarks>
public sealed class AdviceQueryCache<TEntity, TResult, T> : IRepositoryQueryAdvisor<TEntity, TResult, T>
    where TEntity : class
{
    #region IRepositoryQueryAdvisor<TEntity,TResult,T> Members

    public int Order => AdviceQueryCache.DefaultOrder;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext                     ctx,
        QueryContext<TEntity, TResult, T> context,
        CancellationToken                 ct = default
    ) {
        if (context.Options.IgnoreCache || context.HasOpenWriteUnitOfWork) {
            return AdviseResult.Continue;
        }

        var queryKey = context.ToCacheKey();
        if (string.IsNullOrWhiteSpace(queryKey)) {
            return AdviseResult.Continue;
        }

        var sourceKey    = context.Repository is IRepositorySource source ? source.SourceKey : null;
        var cache        = ctx.ServiceProvider.GetRequiredService<ICacheProvider>();
        var queryContext = ctx.ServiceProvider.GetService<QueryCacheContext>();
        var key          = await CacheGeneration<TEntity>.CaptureAsync(cache, queryContext, context, queryKey, sourceKey, ct);
        if (string.IsNullOrWhiteSpace(key)) {
            return AdviseResult.Continue;
        }

        var bytes = await cache.GetAsync(key, ct);
        if (bytes is not null && JsonSerializer.Deserialize<T>(bytes) is { } result) {
            queryContext?.Remove(context);
            context.Result = result;
            return AdviseResult.Handle;
        }

        if (queryContext?.TryAddKey(context, key) == true) {
            context.OnCompleted(queryContext.Remove);
            context.PrepareCacheFill();
        }

        return AdviseResult.Continue;
    }

    #endregion
}
