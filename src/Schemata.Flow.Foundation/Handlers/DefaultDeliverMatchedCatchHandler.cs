using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;

namespace Schemata.Flow.Foundation.Handlers;

internal sealed class DefaultDeliverMatchedCatchHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>(
    FlowHandlerSupport<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource> support
)
    : IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
    where TCompensation : SchemataProcessCompensation, new()
    where TParticipant : SchemataProcessParticipant, new()
    where TSource : SchemataProcessSource, new()
{
    public async Task<SignalDeliveryResult> HandleAsync(
        DeliverMatchedCatchRequest request,
        AdviceContext              advice,
        CancellationToken          ct = default
    ) {
        if (request.Elements is not { Count: > 0 }) {
            return new(request.ProcessCanonicalName, SignalDeliveryStatus.NoLongerWaiting);
        }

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
                    new QueryOptions(IgnoreOwner: true, IgnoreCache: true));
                if (process is null || ProcessStates.IsTerminal(process.State)) {
                    return;
                }

                target = process;
                var registration = support.ResolveRegistration(process);
                var isMessage    = !string.IsNullOrEmpty(request.Token);
                var trigger = isMessage ? FlowEventMatcher.MessageNamed(request.EventName) : FlowEventMatcher.SignalNamed(request.EventName);
                var engine = support.ResolveEngine(registration);

                var processName = process.CanonicalName
                    ?? throw new InvalidOperationException("Process canonical name is required.");
                var tokens = await FlowHandlerSupport<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>
                    .LoadTokensAsync(scope, processName, current, ignoreCache: true);
                var context = await support.CreateExecutionContextAsync(scope, process, principal: null, advice, current);
                var targets = await engine.FindTriggerTargetsAsync(
                    registration.Definition, process, tokens, context, trigger, current);
                var selected = targets.Where(target => (!isMessage || target.TokenName == request.Token)
                                                     && request.Elements.Contains(target.ElementName))
                                      .ToArray();
                if (selected.Length == 0) return;
                if (isMessage && selected.Length != 1) {
                    throw new FailedPreconditionException(FlowResources.PROCESS_TOKEN_NOT_READY);
                }

                noDeliveryStatus = await support.DeliverCohortsAsync(
                    scope, registration, engine, process, tokens, context, trigger, selected, request.Payload,
                    principal: null, advice, committed, current);
            }, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            return new(request.ProcessCanonicalName, SignalDeliveryStatus.Canceled);
        } catch (Exception ex) {
            if (target is not null) {
                try {
                    await support.Notifier.NotifyFailedAsync(target, ex, CancellationToken.None);
                } catch {
                    // Failure notifications must never mask the primary persistence or execution error.
                }
            }

            return new(request.ProcessCanonicalName, SignalDeliveryStatus.Failed, ex);
        }

        if (committed.Count == 0) {
            return new(request.ProcessCanonicalName, noDeliveryStatus);
        }

        foreach (var snapshot in committed) {
            await support.NotifyTransitionResultAsync(snapshot, ct);
        }

        return new(request.ProcessCanonicalName, SignalDeliveryStatus.Delivered);
    }
}
