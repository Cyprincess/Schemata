using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Dispatch;
using Schemata.Abstractions.Advisors;

namespace Schemata.Flow.Foundation.Handlers;

internal sealed class DefaultDeliverSignalHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>(
    FlowHandlerSupport<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource> support
)
    : IRequestHandler<DeliverSignalRequest, SignalDeliveryResult>
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
    where TCompensation : SchemataProcessCompensation, new()
    where TParticipant : SchemataProcessParticipant, new()
    where TSource : SchemataProcessSource, new()
{
    public async Task<SignalDeliveryResult> HandleAsync(DeliverSignalRequest request, AdviceContext advice, CancellationToken ct = default) {
        var committed = new List<ProcessSnapshot>();
        var noDeliveryStatus = SignalDeliveryStatus.NoLongerWaiting;
        SchemataProcess? target = null;

        try {
            await support.Persistence.ExecuteAsync(support.Services, async (scope, current) => {
                committed.Clear();
                noDeliveryStatus = SignalDeliveryStatus.NoLongerWaiting;

                var process = await scope.Processes.FirstOrDefaultAsync(
                    query => query.Where(candidate => candidate.CanonicalName == request.ProcessCanonicalName),
                    current,
                    new QueryOptions(IgnoreOwner: true));
                if (process is null) {
                    return;
                }

                target = process;
                var registration = support.ResolveRegistration(process);
                var signal = FlowEventMatcher.SignalNamed(request.SignalName);
                var engine = support.ResolveEngine(registration);
                var tokens  = await FlowHandlerSupport<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>.LoadTokensAsync(scope, process.CanonicalName ?? throw new InvalidOperationException("Process canonical name is required."), current);
                var context = await support.CreateExecutionContextAsync(scope, process, request.Principal, advice, current);
                var targets = await engine.FindTriggerTargetsAsync(
                    registration.Definition, process, tokens, context, signal, current);
                var selected = string.IsNullOrEmpty(request.Token)
                    ? targets
                    : targets.Where(target => target.TokenName == request.Token).ToArray();
                if (selected.Count == 0) return;

                if (support.Access is { } access && request.Principal is not null) {
                    var names = selected.Select(match => match.TokenName).ToHashSet();
                    await access.RequireEligibilityAsync(FlowConstants.Operations.Signal, process,
                        tokens.Where(candidate => candidate.CanonicalName is { } name && names.Contains(name)).ToArray(),
                        request.Principal, scope.UnitOfWork, current);
                }

                noDeliveryStatus = await support.DeliverCohortsAsync(
                    scope, registration, engine, process, tokens, context, signal, selected, request.Payload,
                    request.Principal, advice, committed, current);
            }, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            return Result(SignalDeliveryStatus.Canceled);
        } catch (Exception ex) {
            if (target is not null) {
                await support.Notifier.NotifyFailedAsync(target, ex, CancellationToken.None);
            }

            return Result(SignalDeliveryStatus.Failed, ex);
        }

        if (committed.Count == 0) {
            return Result(noDeliveryStatus);
        }

        foreach (var snapshot in committed) {
            await support.NotifyTransitionResultAsync(snapshot, ct);
        }

        return Result(SignalDeliveryStatus.Delivered);

        SignalDeliveryResult Result(SignalDeliveryStatus status, Exception? error = null) =>
            new(request.ProcessCanonicalName, status, error) {
                DefinitionName = target?.DefinitionName,
                DefinitionVersion = target?.DefinitionVersion,
            };
    }
}
