using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Activity = Schemata.Flow.Skeleton.Models.Activity;
using EventSubProcess = Schemata.Flow.Skeleton.Models.EventSubProcess;
using EventPosition = Schemata.Flow.Skeleton.Models.EventPosition;
using FlowEvent = Schemata.Flow.Skeleton.Models.FlowEvent;
using Signal = Schemata.Flow.Skeleton.Models.Signal;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Dispatch;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Abstractions.Advisors;

namespace Schemata.Flow.Foundation.Handlers;

internal sealed class DefaultThrowSignalHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>(
    FlowHandlerSupport<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource> support
)
    : IRequestHandler<ThrowSignalRequest, IReadOnlyList<SignalDeliveryResult>>
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
    where TCompensation : SchemataProcessCompensation, new()
    where TParticipant : SchemataProcessParticipant, new()
    where TSource : SchemataProcessSource, new()
{
    private const int ProcessLookupBatchSize = 256;

    public async Task<IReadOnlyList<SignalDeliveryResult>> HandleAsync(
        ThrowSignalRequest request,
        AdviceContext      context,
        CancellationToken  ct = default
    ) {
        var runner         = context.ServiceProvider.GetRequiredService<IMessageExecutionScopeRunner>();
        var messageContext = await MessageContexts.CaptureAsync(context.ServiceProvider, ct);
        var candidates     = await SnapshotSignalCandidatesAsync(runner, messageContext, request.SignalName, ct);
        if (candidates.Count == 0) {
            return [];
        }

        var concurrency = support.SignalBroadcastConcurrency;
        var results     = new SignalDeliveryResult?[candidates.Count];
        var pending     = new List<Task<(int Index, SignalDeliveryResult Result)>>(concurrency);

        using var gate = new SemaphoreSlim(concurrency, concurrency);
        try {
            for (var index = 0; index < candidates.Count; index++) {
                if (ct.IsCancellationRequested) {
                    results[index] = candidates[index].Result(SignalDeliveryStatus.Canceled);
                    continue;
                }

                try {
                    await gate.WaitAsync(ct);
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                    results[index] = candidates[index].Result(SignalDeliveryStatus.Canceled);
                    continue;
                }

                pending.Add(DeliverInOwnScopeAsync(index, candidates[index], request, runner, messageContext, gate, ct));
                if (pending.Count >= concurrency) {
                    await DrainOneAsync(pending, results);
                }
            }
        } finally {
            while (pending.Count > 0) {
                await DrainOneAsync(pending, results);
            }
        }

        return results.OfType<SignalDeliveryResult>().ToList();
    }

    private async ValueTask<IReadOnlyList<SignalCandidate>> SnapshotSignalCandidatesAsync(
        IMessageExecutionScopeRunner runner,
        MessageContext               messageContext,
        string                       signalName,
        CancellationToken            ct
    ) {
        var candidates = await runner.RunAsync(messageContext, async (services, token) => {
            var found     = new List<SignalCandidate>();
            var tokens    = services.GetRequiredService<IRepository<TToken>>();
            var processes = services.GetRequiredService<IRepository<TProcess>>();

            // Collect waiting processes and active boundary-catch hosts in one token scan so each
            // process row and definition is resolved at most once.
            var matches = new Dictionary<string, (bool Waiting, bool ActiveHost)>(StringComparer.Ordinal);
            await foreach (var current in tokens.ListAsync<TToken>(
                               q => q.Where(t => t.WaitingAtName != null || t.State == "Active"), token)) {
                if (string.IsNullOrEmpty(current.Process)) {
                    continue;
                }

                matches.TryGetValue(current.Process, out var flags);
                matches[current.Process] = current.WaitingAtName is not null
                    ? (true, flags.ActiveHost)
                    : (flags.Waiting, true);
            }

            foreach (var names in matches.Keys.Chunk(ProcessLookupBatchSize)) {
                await foreach (var process in processes.ListAsync(
                                   q => q.Where(p => p.CanonicalName != null && names.Contains(p.CanonicalName)), token)) {
                    if (process.CanonicalName is { } name && matches.TryGetValue(name, out var flags)
                        && IsSignalCandidate(process, signalName, flags.Waiting, flags.ActiveHost)) {
                        found.Add(new(name, process.DefinitionName, process.DefinitionVersion));
                    }
                }
            }

            return found;
        }, ct);

        candidates.Sort(static (x, y) => string.CompareOrdinal(x.Name, y.Name));
        return candidates;
    }

    private bool IsSignalCandidate(SchemataProcess process, string signalName, bool waiting, bool activeHost) {
        ProcessRegistration registration;
        try {
            registration = support.ResolveRegistration(process);
        } catch (FailedPreconditionException) {
            return true;
        }

        if (waiting && registration.Definition.Signals.Any(signal => signal.Name == signalName)) {
            return true;
        }

        return registration.Definition.AllElements.OfType<FlowEvent>().Any(evt =>
            evt.Definition is Signal signal && signal.Name == signalName
            && ((waiting && evt.Position == EventPosition.IntermediateCatch)
             || (activeHost && evt is { Position: EventPosition.Boundary, AttachedTo: Activity })))
            || registration.Definition.AllElements.OfType<EventSubProcess>().Any(subProcess =>
                subProcess.Children.OfType<FlowEvent>().Any(evt =>
                    evt is { Position: EventPosition.Start, Definition: Signal signal } && signal.Name == signalName));
    }

    private async Task<(int Index, SignalDeliveryResult Result)> DeliverInOwnScopeAsync(
        int                          index,
        SignalCandidate              candidate,
        ThrowSignalRequest           request,
        IMessageExecutionScopeRunner runner,
        MessageContext               messageContext,
        SemaphoreSlim                gate,
        CancellationToken            ct
    ) {
        try {
            var result = await runner.RunAsync(messageContext, async (services, token) => {
                var executor = services.GetRequiredService<IRequestExecutor>();
                var inner = new DeliverSignalRequest(
                    candidate.Name,
                    request.SignalName,
                    request.Payload,
                    request.Token,
                    request.Principal);
                return await executor.StartAsync<ResourceMethodRequest<TProcess, DeliverSignalRequest, SignalDeliveryResult>, SignalDeliveryResult>(
                    new(FlowConstants.Operations.Deliver, candidate.Name, inner, request.Principal), services, token);
            }, ct);
            return (index, result with {
                DefinitionName = result.DefinitionName ?? candidate.DefinitionName,
                DefinitionVersion = result.DefinitionVersion ?? candidate.DefinitionVersion,
            });
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            return (index, candidate.Result(SignalDeliveryStatus.Canceled));
        } catch (Exception ex) {
            return (index, candidate.Result(SignalDeliveryStatus.Failed, ex));
        } finally {
            gate.Release();
        }
    }

    private sealed record SignalCandidate(string Name, string DefinitionName, string DefinitionVersion)
    {
        internal SignalDeliveryResult Result(SignalDeliveryStatus status, Exception? error = null) =>
            new(Name, status, error) { DefinitionName = DefinitionName, DefinitionVersion = DefinitionVersion };
    }

    private static async Task DrainOneAsync(
        List<Task<(int Index, SignalDeliveryResult Result)>> pending,
        SignalDeliveryResult?[]                              results
    ) {
        var completed = await Task.WhenAny(pending);
        pending.Remove(completed);
        var (index, result) = await completed;
        results[index] = result;
    }
}
