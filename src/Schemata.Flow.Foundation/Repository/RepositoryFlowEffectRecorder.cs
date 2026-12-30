#nullable enable

using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Runtime;

namespace Schemata.Flow.Foundation;

/// <summary>
///     Repository-backed effect claims and settlements committed independently of the Flow transition.
///     The effect repository must permit an independent write while the transition is open.
/// </summary>
/// <typeparam name="TEffectIntent">The persisted effect-intent entity type registered by the host.</typeparam>
public sealed class RepositoryFlowEffectRecorder<TEffectIntent>(IServiceScopeFactory scopes) : IFlowEffectRecorder
    where TEffectIntent : SchemataFlowEffectIntent, new()
{
    /// <inheritdoc />
    public async ValueTask<long> CountIntentsAsync(string token, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRepository<TEffectIntent>>().LongCountAsync(
            query => query.Where(row => row.Token == token && row.State == FlowEffectState.Completed), ct);
    }

    /// <inheritdoc />
    public async ValueTask<FlowEffectIntent> RecordIntentAsync(
        FlowEffectIntent intent, IUnitOfWork unitOfWork, CancellationToken ct
    ) {
        try {
            await using var scope = scopes.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEffectIntent>>();
            await using var claim = repository.Begin(IsolationLevel.Serializable);
            if (await FindAsync(repository, intent.RequestId, ct) is { } existing) {
                return ToIntent(existing, existing: true);
            }

            var row = new TEffectIntent {
                RequestId = intent.RequestId,
                Process   = intent.Process,
                Token     = intent.Token,
                Task      = intent.Task,
                State     = FlowEffectState.Recorded,
            };
            var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<TEffectIntent>>();
            if (await mutation.CreateAsync(row, claim, ct) != MutationResult.Applied) {
                throw new FailedPreconditionException("The Flow effect claim was not applied.");
            }
            await claim.CommitAsync(ct);
            return ToIntent(row, existing: false);
        } catch (AlreadyExistsException) {
            await using var scope = scopes.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEffectIntent>>();
            if (await FindAsync(repository, intent.RequestId, ct) is { } winner) {
                return ToIntent(winner, existing: true);
            }
            throw;
        }
    }

    /// <inheritdoc />
    public ValueTask RecordCompletionAsync(string requestId, IUnitOfWork unitOfWork, CancellationToken ct) =>
        SettleAsync(requestId, FlowEffectState.Completed, ct);

    /// <inheritdoc />
    public ValueTask RecordOutcomeUnknownAsync(string requestId, CancellationToken ct) =>
        SettleAsync(requestId, FlowEffectState.OutcomeUnknown, ct);

    private async ValueTask SettleAsync(string requestId, FlowEffectState state, CancellationToken ct) {
        await using var scope = scopes.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEffectIntent>>();
        var row = await FindAsync(repository, requestId, ct)
                  ?? throw new FailedPreconditionException("The Flow effect claim could not be found for settlement.");
        if (row.State == state || row.State == FlowEffectState.Completed) return;

        row.State = state;
        var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<TEffectIntent>>();
        if (await mutation.UpdateAsync(row, ct: ct) != MutationResult.Applied) {
            throw new FailedPreconditionException("The Flow effect settlement was not applied.");
        }
    }

    private static ValueTask<TEffectIntent?> FindAsync(IRepository<TEffectIntent> repository, string requestId, CancellationToken ct) =>
        repository.FirstOrDefaultAsync(query => query.Where(row => row.RequestId == requestId), ct, new(IgnoreCache: true));

    private static FlowEffectIntent ToIntent(TEffectIntent row, bool existing) => new() {
        RequestId  = row.RequestId,
        Process    = row.Process,
        Token      = row.Token,
        Task       = row.Task,
        State      = row.State,
        IsExisting = existing,
    };
}
