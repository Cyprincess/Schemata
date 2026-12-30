using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Tests.Shared;

internal sealed class AutoNameAdvisor<TEntity> : IRepositoryAddAdvisor<TEntity>
    where TEntity : class
{
    public int Order => AdviceAddCanonicalName.DefaultOrder - 1;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext        ctx,
        IRepository<TEntity> repo,
        TEntity              entity,
        MutationOptions      options,
        CancellationToken    ct = default
    ) {
        if (entity is ICanonicalName named) {
            named.Name ??= $"auto-{Guid.NewGuid():n}";
        }

        if (entity is IIdentifier id && id.Uid == Guid.Empty) {
            id.Uid = Guid.NewGuid();
        }

        return Task.FromResult(AdviseResult.Continue);
    }
}

internal sealed class ToggleVetoAdvisor<TEntity>(Func<bool> shouldVeto) : IRepositoryAddAdvisor<TEntity>
    where TEntity : class
{
    public int Order => int.MaxValue;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext        ctx,
        IRepository<TEntity> repo,
        TEntity              entity,
        MutationOptions      options,
        CancellationToken    ct = default
    ) => Task.FromResult(shouldVeto() ? AdviseResult.Handle : AdviseResult.Continue);
}
