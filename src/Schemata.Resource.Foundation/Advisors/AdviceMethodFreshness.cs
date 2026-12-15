using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common.Errors;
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
///     request ETag with the loaded entity's <see cref="IConcurrency.Timestamp" />.
/// </summary>
/// <remarks>
///     <para>
///         The check fires whenever the request implements <see cref="IFreshness" /> and supplies a
///         non-empty ETag: any value that differs from the entity's current weak tag — including
///         strong-format or malformed tags — raises <see cref="AbortedException" /> (AIP-154:
///         a provided mismatching etag MUST abort). Only an absent or whitespace tag opts out.
///     </para>
/// </remarks>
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
        var entity = execution.Entity!;
        if (!FreshnessHelper.TryGetEntityTag(entity, out var expected)) {
            return Task.FromResult(AdviseResult.Continue);
        }

        var tag = execution.Request is IFreshness freshness ? freshness.EntityTag : null;

        if (string.IsNullOrWhiteSpace(tag)) {
            return Task.FromResult(AdviseResult.Continue);
        }

        if (tag != expected) {
            throw SchemataResourceErrors.Aborted<TEntity>(entity.CanonicalName);
        }

        return Task.FromResult(AdviseResult.Continue);
    }

    #endregion
}
