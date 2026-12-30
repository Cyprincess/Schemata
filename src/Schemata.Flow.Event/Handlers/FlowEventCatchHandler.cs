using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation.Entities;
using Schemata.Event.Skeleton;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;

namespace Schemata.Flow.Event.Handlers;

/// <summary>
///     Delivers message and signal catches by correlating them through the event bus. Maintains the
///     <see cref="SchemataEventSubscription" /> rows for BPMN intermediate message and signal catches,
///     including those reached through an event-based gateway, and for boundary message and signal
///     catches attached to the activity hosting the active token.
/// </summary>
/// <remarks>
///     The single-token state machine waits at the host activity for boundary message and signal
///     events, so boundary subscriptions follow the token's active state (<see cref="TokenSnapshot.WaitingAtName" />
///     is empty) rather than a waiting element. Multi-token engines plugged in via keyed
///     <c>IFlowRuntime</c> may bridge boundary catches by following the intermediate-catch
///     subscription pattern.
/// </remarks>
public sealed class FlowEventCatchHandler : IFlowCatchHandler
{
    // A staged subscription may not be queryable before the provider saves; null records a staged removal.
    private readonly Dictionary<IUnitOfWork, Dictionary<string, SchemataEventSubscription?>> _staged =
        new(ReferenceEqualityComparer.Instance);

    static FlowEventCatchHandler() {
        LocalizedMessageFormatter.Register(FlowResources.ResourceManager);
    }

    #region IFlowCatchHandler Members

    public bool Handles(FlowCatchKind kind) {
        return kind is FlowCatchKind.Message or FlowCatchKind.Signal;
    }

    public async ValueTask ArmAsync(FlowTransitionContext context, CancellationToken ct = default) {
        if (context.Definition is not { } definition) {
            return;
        }

        var token    = context.Token;
        var removals = new List<(string ElementName, IEventDefinition EventDef, string? HostName)>();

        // PreviousWaitingAtName is the only source for the waiting element being left, so its
        // subscription can be removed when the token moved off it.
        if (!string.IsNullOrEmpty(context.PreviousWaitingAtName)
         && context.PreviousWaitingAtName != token.WaitingAtName) {
            var oldElement = definition.AllElements.FirstOrDefault(e => e.Name == context.PreviousWaitingAtName);
            foreach (var (elementName, eventDef) in ResolveCatchEventDefinitions(oldElement, definition)) {
                removals.Add((elementName, eventDef, null));
            }
        }

        // Boundary subscriptions follow the host activity rather than a waiting element, so they are
        // removed when the token leaves the host — by completion, boundary fire, or termination. A
        // token that turned terminal while keeping its host name (e.g. a terminate that changed no
        // position) left the host the same way; the previous state comes from the transition row,
        // since the snapshot token rows already carry the new state.
        var previousState = PreviousStateOf(context);
        var leftHost = !string.IsNullOrEmpty(previousState)
                    && (previousState != token.StateName
                     || !string.Equals(token.Status, "Active", StringComparison.Ordinal));
        if (leftHost
         && definition.AllElements.FirstOrDefault(e => e.Name == previousState) is Activity previousHost) {
            foreach (var (elementName, eventDef) in ResolveBoundaryCatchEventDefinitions(previousHost, definition)) {
                removals.Add((elementName, eventDef, previousHost.Name));
            }
        }

        var upserts = new List<(string ElementName, IEventDefinition EventDef)>();
        if (!string.IsNullOrEmpty(token.WaitingAtName)) {
            var newElement = definition.AllElements.FirstOrDefault(e => e.Name == token.WaitingAtName);
            foreach (var (elementName, eventDef) in ResolveCatchEventDefinitions(newElement, definition)) {
                upserts.Add((elementName, eventDef));
            }
        } else if (string.Equals(token.Status, "Active", StringComparison.Ordinal)
                && definition.AllElements.FirstOrDefault(e => e.Name == token.StateName) is Activity host) {
            // An active token parked on a host activity has no waiting element, but its boundary
            // message/signal catches are live: arm them so inbound events can be routed here.
            foreach (var (elementName, eventDef) in ResolveBoundaryCatchEventDefinitions(host, definition)) {
                upserts.Add((elementName, eventDef));
            }
        }

        if (removals.Count == 0 && upserts.Count == 0) {
            return;
        }

        if (context.UnitOfWork is not { } unitOfWork) {
            throw new FailedPreconditionException(
                FlowResources.FLOW_EVENT_SUBSCRIPTION_REQUIRES_UNIT_OF_WORK,
                new Dictionary<string, string?> { ["token"] = context.Token.CanonicalName });
        }

        var processName = context.Snapshot.Process.CanonicalName
            ?? throw new InvalidOperationException("Process canonical name is required.");
        var services = context.Execution.Services;

        // Require both dynamic matching source and subscription storage only when maintaining waits.
        _ = services.GetRequiredService<IEventSubscriptionSource>();
        var subscriptions = services.GetRequiredService<IRepository<SchemataEventSubscription>>();
        var mutations     = services.GetRequiredService<IResourceMutation<SchemataEventSubscription>>();
        subscriptions.Join(unitOfWork);

        foreach (var (elementName, eventDef, hostName) in removals) {
            await RemoveOwnedSubscriptionAsync(subscriptions, mutations, context, processName, elementName, eventDef, hostName, unitOfWork, ct);
        }

        foreach (var (elementName, eventDef) in upserts) {
            await UpsertAsync(subscriptions, mutations, processName, elementName, eventDef, token.CanonicalName, unitOfWork, ct);
        }
    }

    #endregion

    private async Task UpsertAsync(
        IRepository<SchemataEventSubscription>       subscriptions,
        IResourceMutation<SchemataEventSubscription> mutations,
        string                                       processName,
        string                                       elementName,
        IEventDefinition                             eventDef,
        string                                       tokenCanonical,
        IUnitOfWork                                  unitOfWork,
        CancellationToken                            ct
    ) {
        var token = eventDef is Message ? tokenCanonical : null;
        var subscriptionId = SubscriptionId(processName, elementName, token);
        var existing = await FindSubscriptionAsync(subscriptions, _staged.GetValueOrDefault(unitOfWork), subscriptionId, ct);
        if (existing is null) {
            var created = new SchemataEventSubscription {
                SubscriptionId    = subscriptionId,
                Kind              = FlowConstants.EventSubscriptions.Kind,
                Element           = elementName,
                EventType         = eventDef.Name,
                Target            = processName,
                Token             = token,
                CorrelationFilter = CreateFilter(processName, token),
            };
            if (await mutations.CreateAsync(created, unitOfWork, ct) != MutationResult.Applied) {
                throw new FailedPreconditionException();
            }

            Stage(unitOfWork, subscriptionId, created);
            return;
        }

        var filter = existing.CorrelationFilter;
        if (token is not null && !HasMessageFilter(filter, processName, token)) {
            filter = CreateFilter(processName, token);
        }
        if (existing.Kind == FlowConstants.EventSubscriptions.Kind && existing.Element == elementName
         && existing.EventType == eventDef.Name && existing.Target == processName && existing.Token == token
         && ReferenceEquals(existing.CorrelationFilter, filter)) {
            return;
        }

        var previous = (existing.Kind, existing.Element, existing.EventType, existing.Target, existing.Token, existing.CorrelationFilter);
        (existing.Kind, existing.Element, existing.EventType, existing.Target, existing.Token, existing.CorrelationFilter) =
            (FlowConstants.EventSubscriptions.Kind, elementName, eventDef.Name, processName, token, filter);
        try {
            if (await mutations.UpdateAsync(existing, unitOfWork, ct: ct) != MutationResult.Applied) {
                throw new FailedPreconditionException();
            }
        } catch {
            (existing.Kind, existing.Element, existing.EventType, existing.Target, existing.Token, existing.CorrelationFilter) = previous;
            throw;
        }

        Stage(unitOfWork, subscriptionId, existing);
    }

    private static Dictionary<string, string> CreateFilter(string process, string? token) {
        var filter = new Dictionary<string, string>(StringComparer.Ordinal);
        if (token is not null) {
            filter.Add(FlowConstants.EventSubscriptions.ProcessKey, process);
            filter.Add(FlowConstants.EventSubscriptions.TokenKey, token);
        }
        return filter;
    }

    private static bool HasMessageFilter(Dictionary<string, string>? filter, string process, string token) {
        if (filter is not { Count: 2 }) return false;
        foreach (var (key, value) in filter) {
            if (key == FlowConstants.EventSubscriptions.ProcessKey && value == process) continue;
            if (key == FlowConstants.EventSubscriptions.TokenKey && value == token) continue;
            return false;
        }
        return true;
    }

    private async Task RemoveSubscriptionAsync(
        IRepository<SchemataEventSubscription>       subscriptions,
        IResourceMutation<SchemataEventSubscription> mutations,
        string                                       subscriptionId,
        IUnitOfWork                                  unitOfWork,
        CancellationToken                            ct
    ) {
        var existing = await FindSubscriptionAsync(subscriptions, _staged.GetValueOrDefault(unitOfWork), subscriptionId, ct);
        if (existing is null) return;

        if (await mutations.DeleteAsync(existing, unitOfWork, ct: ct) != MutationResult.Applied) {
            throw new FailedPreconditionException();
        }

        Stage(unitOfWork, subscriptionId, null);
    }

    private static ValueTask<SchemataEventSubscription?> FindSubscriptionAsync(
        IRepository<SchemataEventSubscription> subscriptions,
        Dictionary<string, SchemataEventSubscription?>? staged,
        string subscriptionId,
        CancellationToken ct
    ) {
        return staged is not null && staged.TryGetValue(subscriptionId, out var pending)
            ? new(pending)
            : subscriptions.FirstOrDefaultAsync(q => q.Where(s => s.SubscriptionId == subscriptionId), ct);
    }

    private void Stage(IUnitOfWork unitOfWork, string subscriptionId, SchemataEventSubscription? row) {
        if (!_staged.TryGetValue(unitOfWork, out var staged)) {
            staged = new(StringComparer.Ordinal);
            _staged.Add(unitOfWork, staged);
            unitOfWork.AddRollbackSink(() => _staged.Remove(unitOfWork));
            unitOfWork.AddCommitSink(CommitOrders.Domain, _ => {
                _staged.Remove(unitOfWork);
                return Task.CompletedTask;
            });
        }

        staged[subscriptionId] = row;
    }

    private static string SubscriptionId(string processName, string elementName, string? token) {
        return $"{FlowConstants.EventSubscriptions.Kind}:{processName}:{elementName}:{token ?? "broadcast"}";
    }

    private async Task RemoveOwnedSubscriptionAsync(
        IRepository<SchemataEventSubscription>       subscriptions,
        IResourceMutation<SchemataEventSubscription> mutations,
        FlowTransitionContext                        context,
        string                                       processName,
        string                                       elementName,
        IEventDefinition                             eventDef,
        string?                                      hostName,
        IUnitOfWork                                  unitOfWork,
        CancellationToken                            ct
    ) {
        // Identity must match UpsertAsync: messages are token-scoped, signals are the shared
        // process-level broadcast row, which survives until its last owning catch leaves.
        var subscriptionToken = eventDef is Message ? context.Token.CanonicalName : null;
        if (subscriptionToken is null && HasLiveOwner(context, elementName, hostName)) {
            return;
        }

        await RemoveSubscriptionAsync(subscriptions, mutations, SubscriptionId(processName, elementName, subscriptionToken), unitOfWork, ct);
    }

    private static bool HasLiveOwner(FlowTransitionContext context, string elementName, string? hostName) {
        foreach (var other in context.Snapshot.Tokens) {
            if (!TokenStates.Live.Contains(other.State ?? string.Empty)) {
                continue;
            }

            if (hostName is not null) {
                if (other.State == "Active" && string.IsNullOrEmpty(other.WaitingAtName) && other.StateName == hostName) {
                    return true;
                }

                continue;
            }

            if (other.WaitingAtName == elementName) {
                return true;
            }

            // A token waiting at an event-based gateway co-owns the broadcast rows of the
            // gateway's outgoing signal catches: its waiting element is the gateway, not the catch.
            if (context.Definition is { } definition
             && other.WaitingAtName is { } waitingAt
             && definition.AllElements.FirstOrDefault(e => e.Name == waitingAt) is EventBasedGateway gateway
             && definition.AllFlows.Any(flow => flow.Source == gateway
                                             && flow.Target is FlowEvent { Position: EventPosition.IntermediateCatch } outgoing
                                             && outgoing.Name == elementName)) {
                return true;
            }
        }

        return false;
    }

    private static string? PreviousStateOf(FlowTransitionContext context) {
        return context.Snapshot.Transitions
                      .Where(transition => transition.Token == context.Token.CanonicalName)
                      .Select(transition => transition.Previous)
                      .FirstOrDefault();
    }

    private static IEnumerable<(string ElementName, IEventDefinition Definition)> ResolveBoundaryCatchEventDefinitions(
        Activity          host,
        ProcessDefinition definition
    ) {
        foreach (var evt in definition.AllElements.OfType<FlowEvent>()) {
            if (evt is not { Position: EventPosition.Boundary, Definition: Message or Signal }) {
                continue;
            }

            if (!ReferenceEquals(evt.AttachedTo, host)) {
                continue;
            }

            yield return (evt.Name, evt.Definition);
        }
    }

    private static IEnumerable<(string ElementName, IEventDefinition Definition)> ResolveCatchEventDefinitions(
        FlowElement?      element,
        ProcessDefinition definition
    ) {
        if (element is FlowEvent { Position: EventPosition.IntermediateCatch, Definition: Message or Signal } evt) {
            yield return (evt.Name, evt.Definition);
        } else if (element is EventBasedGateway gateway) {
            foreach (var flow in definition.AllFlows.Where(f => f.Source == gateway)) {
                if (flow.Target is FlowEvent {
                    Position: EventPosition.IntermediateCatch, Definition: Message or Signal,
                } catchEvt) {
                    yield return (catchEvt.Name, catchEvt.Definition);
                }
            }
        }
    }
}
