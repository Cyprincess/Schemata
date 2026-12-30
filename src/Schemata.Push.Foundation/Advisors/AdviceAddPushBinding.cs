using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.Foundation.Advisors;

/// <summary>Order constants for <see cref="AdviceAddPushBinding{TPushSubscription}" />.</summary>
public static class AdviceAddPushBinding
{
    /// <summary>
    ///     Default execution order: after <see cref="AdviceAddCanonicalName{TEntity}" /> and before
    ///     <see cref="AdviceAddValidation{TEntity}" /> (125,000,000).
    /// </summary>
    public const int DefaultOrder = AdviceAddCanonicalName.DefaultOrder + 5_000_000;
}

/// <summary>
///     Mints an independent <see cref="SchemataPushSubscription.BindingVersion" /> whenever a new
///     subscription row is added, ignoring any caller-supplied value.
/// </summary>
/// <typeparam name="TPushSubscription">The persisted subscription entity type.</typeparam>
public sealed class AdviceAddPushBinding<TPushSubscription> : IRepositoryAddAdvisor<TPushSubscription>
    where TPushSubscription : SchemataPushSubscription
{
    #region IRepositoryAddAdvisor<TPushSubscription> Members

    public int Order => AdviceAddPushBinding.DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext                  ctx,
        IRepository<TPushSubscription> repository,
        TPushSubscription              entity,
        MutationOptions                options,
        CancellationToken              ct
    ) {
        entity.BindingVersion = Guid.NewGuid();
        if (ctx.ServiceProvider.GetRequiredService<PushSubscriptionScope<TPushSubscription>>().GetEnrollment(entity) is { } binding) {
            entity.ProtectedBinding = ctx.ServiceProvider.GetRequiredService<PushBindingProtection>().ProtectBinding(entity, binding);
        }

        return Task.FromResult(AdviseResult.Continue);
    }

    #endregion
}
