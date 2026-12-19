using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;

namespace Schemata.Resource.Skeleton.Advisors;

/// <summary>Computes the resource ETag used for output and for comparing a supplied ETag.</summary>
public interface IEntityTagProvider
{
    /// <summary>
    ///     Computes the response ETag for <paramref name="detail" />
    ///     per <seealso href="https://google.aip.dev/154">AIP-154: Resource freshness validation</seealso>.
    /// </summary>
    /// <typeparam name="TEntity">The registered entity type.</typeparam>
    /// <typeparam name="TDetail">The entity or its response projection.</typeparam>
    /// <param name="detail">The resource representation. A projected detail must yield the same tag as its entity.</param>
    /// <param name="ctx">The dispatch's advisor context.</param>
    /// <returns>The current ETag, or <see langword="null" /> when the resource has no freshness tag.</returns>
    string? GetEntityTag<TEntity, TDetail>(TDetail? detail, AdviceContext ctx)
        where TEntity : class, ICanonicalName
        where TDetail : class, ICanonicalName;
}
