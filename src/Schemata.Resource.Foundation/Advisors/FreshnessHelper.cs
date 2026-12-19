using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Common.Errors;
using Schemata.Resource.Skeleton.Advisors;

namespace Schemata.Resource.Foundation.Advisors;

internal static class FreshnessHelper
{
    public static void Validate<TEntity>(AdviceContext ctx, TEntity entity, string? supplied)
        where TEntity : class, ICanonicalName {
        if (!string.IsNullOrWhiteSpace(supplied)
         && ctx.ServiceProvider.GetService<IEntityTagProvider>()?.GetEntityTag<TEntity, TEntity>(entity, ctx) is { } expected
         && supplied != expected) {
            throw SchemataResourceErrors.Aborted<TEntity>(entity.CanonicalName);
        }
    }
}
