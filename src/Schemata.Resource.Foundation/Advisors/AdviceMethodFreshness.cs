using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Security.Skeleton;
using Schemata.Resource.Skeleton.Advisors;

namespace Schemata.Resource.Foundation.Advisors;

public static class AdviceMethodFreshness
{
    public const int DefaultOrder = SecurityOrders.ResponseFamily;
}

/// <summary>
///     Enforces optimistic concurrency for instance-scoped AIP-136 custom methods
///     per <seealso href="https://google.aip.dev/154">AIP-154: Resource freshness validation</seealso> by comparing the
///     supplied ETag with the tag computed by the configured <see cref="IEntityTagProvider" />.
///     A mismatch raises <see cref="AbortedException" />.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TRequest">The request DTO type.</typeparam>
/// <typeparam name="TResponse">The custom method's response type.</typeparam>
public sealed class AdviceMethodFreshness<TEntity, TRequest, TResponse> : IResourceMethodAdvisor<TEntity, TRequest, TResponse>
    where TEntity : class, ICanonicalName
    where TRequest : class, ICanonicalName
    where TResponse : class, ICanonicalName
{
    #region IResourceMethodAdvisor<TEntity,TRequest,TResponse> Members

    public int Order => AdviceMethodFreshness.DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext                                         ctx,
        ResourceMethodExecution<TEntity, TRequest, TResponse> execution,
        CancellationToken                                     ct = default
    ) {
        if (execution.Entity is { } entity) {
            FreshnessHelper.Validate(ctx, entity, (execution.Request as IFreshness)?.EntityTag);
        }

        return Task.FromResult(AdviseResult.Continue);
    }

    #endregion
}
