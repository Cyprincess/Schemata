using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.Foundation.Advisors;

/// <summary>Order constants for <see cref="AdviceUpdatePushBinding{TPushSubscription}" />.</summary>
public static class AdviceUpdatePushBinding
{
    /// <summary>
    ///     Default execution order: after <see cref="AdviceUpdateTimestamp{TEntity}" /> (110,000,000).
    /// </summary>
    public const int DefaultOrder = AdviceUpdateTimestamp.DefaultOrder + 10_000_000;
}

/// <summary>
///     Maintains <see cref="SchemataPushSubscription.BindingVersion" /> across updates by reading
///     the persisted binding fields inside the repository's current transaction: rotates the version
///     on soft-delete restoration or any change to binding identity fields, and preserves the
///     persisted version for non-binding updates.
/// </summary>
/// <typeparam name="TPushSubscription">The persisted subscription entity type.</typeparam>
public sealed class AdviceUpdatePushBinding<TPushSubscription> : IRepositoryUpdateAdvisor<TPushSubscription>
    where TPushSubscription : SchemataPushSubscription
{
    #region IRepositoryUpdateAdvisor<TPushSubscription> Members

    public int Order => AdviceUpdatePushBinding.DefaultOrder;

    public async Task<AdviseResult> AdviseAsync(
        AdviceContext                  ctx,
        IRepository<TPushSubscription> repository,
        TPushSubscription              entity,
        MutationOptions                options,
        CancellationToken              ct
    ) {
        var original = await repository.SingleOrDefaultAsync(
            q => q.Where(x => x.Uid == entity.Uid)
                  .Select(x => new {
                      x.Owner,
                      x.Provider,
                      x.ProviderKey,
                      x.CanonicalName,
                      x.DeleteTime,
                      x.BindingVersion,
                  }),
            ct,
            new QueryOptions(IgnoreSoftDelete: true, IgnoreCache: true));

        if (original is null) {
            return AdviseResult.Block;
        }

        var binding = ctx.ServiceProvider.GetRequiredService<PushSubscriptionScope<TPushSubscription>>().GetEnrollment(entity);
        var bindingChanged = binding is not null
                          || !string.Equals(original.Owner, entity.Owner, StringComparison.Ordinal)
                          || !string.Equals(original.Provider, entity.Provider, StringComparison.Ordinal)
                          || !string.Equals(original.ProviderKey, entity.ProviderKey, StringComparison.Ordinal)
                          || !string.Equals(original.CanonicalName, entity.CanonicalName, StringComparison.Ordinal)
                          || (original.DeleteTime is not null && entity.DeleteTime is null);

        if (!bindingChanged) {
            entity.BindingVersion = original.BindingVersion;
            return AdviseResult.Continue;
        }

        entity.BindingVersion = Guid.NewGuid();
        entity.ProtectedState = null;
        if (binding is not null) {
            entity.ProtectedBinding = ctx.ServiceProvider.GetRequiredService<PushBindingProtection>().ProtectBinding(entity, binding);
        } else {
            entity.ProtectedBinding = null;
            entity.Channels = [];
            entity.Topics   = [];
        }

        return AdviseResult.Continue;
    }

    #endregion
}
