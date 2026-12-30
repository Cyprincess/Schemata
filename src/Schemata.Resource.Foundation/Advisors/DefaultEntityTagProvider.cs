using System;
using Microsoft.AspNetCore.WebUtilities;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Resource.Skeleton.Advisors;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Computes a weak ETag (<c>W/"..."</c>) from a non-empty <see cref="IConcurrency.Timestamp" />.
/// </summary>
public sealed class DefaultEntityTagProvider : IEntityTagProvider
{
    #region IEntityTagProvider Members

    public string? GetEntityTag<TEntity, TDetail>(TDetail? detail, AdviceContext ctx)
        where TEntity : class, ICanonicalName
        where TDetail : class, ICanonicalName {
        if (detail is not IConcurrency concurrency) {
            return null;
        }

        if (concurrency.Timestamp == Guid.Empty) {
            return null;
        }

        return $"W/\"{WebEncoders.Base64UrlEncode(concurrency.Timestamp.ToByteArray())}\"";
    }

    #endregion
}
