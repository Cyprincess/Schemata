using Schemata.Flow.Skeleton;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.Skeleton.Utilities;

namespace Schemata.Flow.StateMachine;

/// <summary>Runs supported BPMN process definitions as single-token state machines.</summary>
/// <typeparam name="TProcess">The persisted process entity type registered by the host.</typeparam>
/// <typeparam name="TToken">The persisted token entity type registered by the host.</typeparam>
/// <typeparam name="TTransition">The persisted transition entity type registered by the host.</typeparam>
public sealed class StateMachineEngine<TProcess, TToken, TTransition> : IFlowRuntime<TProcess, TToken, TTransition>
    where TProcess : SchemataProcess
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
{
    static StateMachineEngine() {
        FlowLocalization.EnsureRegistered();
    }

    /// <summary>Engine name registered in <see cref="FlowConstants.Engines"/>.</summary>
    public string EngineName => FlowConstants.Engines.StateMachine;

    public FlowRuntimeCapabilities Capabilities => FlowRuntimeCapabilities.ProcedureTasks;

    /// <summary>Locates the start event, follows its single outgoing flow, and emits the first transition row.</summary>
    public async ValueTask<ProcessSnapshot> StartAsync(
        ProcessDefinition definition,
        TProcess          process,
        FlowExecutionContext context,
        CancellationToken ct = default
    ) {
        var (start, outgoing) = definition.RequireStart();

        var token = TokenFactory<TProcess, TToken>.NewRootToken(process, new(start.Name, null, false));
        await context.CreateTokenAsync(token, ct);
        var resolved = await ResolveTargetStateAsync(definition, process, token, context, outgoing.Target, null, ct);
        TokenAggregator.ApplyAndAggregate(process, token, resolved, [token]);

        return new() {
            Process     = process,
            Tokens      = [token],
            Transitions = [
                TransitionFactory<TTransition>.New(
                process,
                token.CanonicalName,
                null,
                resolved.StateName,
                TransitionKind.Move,
                "Start"),
            ],
        };
    }

    /// <inheritdoc />
    public async ValueTask<ProcessSnapshot> TriggerAsync(
        ProcessDefinition                definition,
        TProcess                         process,
        IReadOnlyList<TToken>             tokens,
        FlowExecutionContext             context,
        IEventDefinition                 trigger,
        IReadOnlyList<(FlowTriggerTarget Target, object? Payload)> deliveries,
        CancellationToken                ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        var (selected, payload) = deliveries.Count == 1 ? deliveries[0] : default;
        var token = ResolveSingleToken(process, tokens, selected?.TokenName);
        if (selected is null
         || definition.FindElementByName(selected.ElementName) is not FlowEvent caught
         || !ReferenceEquals(caught.Definition, selected.Definition)
         || !FlowEventMatcher.Matches(selected.Definition, trigger)
         || !FlowResolver.ExternalCatches(definition, token).Contains(caught)) {
            throw new InvalidArgumentException(
                FlowResources.STATE_MACHINE_INVALID_TRIGGER,
                new Dictionary<string, string?> {
                    ["trigger"] = trigger.Name,
                    ["state"]   = process.State,
                });
        }

        var flow = await ResolveAutoFlowAsync(definition, process, token, context, caught, payload)
            ?? throw Refusal(caught);

        var visited = new HashSet<FlowElement>();
        var target = flow.Target;
        // Resolve the catch's exclusive route before the general walk can invoke procedure tasks.
        // A refusal here leaves the waiting token and its unit of work untouched.
        if (target is ExclusiveGateway) {
            target = await ResolveExclusiveRouteAsync(definition, process, token, context, target, payload, visited);
            if (target is ExclusiveGateway) {
                throw Refusal(target);
            }
        }

        var previousState = token.WaitingAtName ?? token.StateName;
        var resolved = await ResolveTargetStateAsync(definition, process, token, context, target, payload, ct, visited);
        return ApplyResolved(process, token, resolved, previousState, trigger.Name);

        Exception Refusal(FlowElement source) => definition.FirstOutgoing(source) is null
            ? new FailedPreconditionException(FlowResources.STATE_MACHINE_EXCLUSIVE_GATEWAY_NO_OUTGOING,
                new Dictionary<string, string?> { ["name"] = source.Name })
            : context.RefuseTrigger(trigger.Name, process.State);
    }

    /// <summary>Advances the single live token to the next hop, determined by the outgoing flow of the current element.</summary>
    public async ValueTask<ProcessSnapshot> AdvanceAsync(
        ProcessDefinition                   definition,
        TProcess             process,
        IReadOnlyList<TToken> tokens,
        FlowExecutionContext context,
        string?              tokenName = null,
        CancellationToken                   ct        = default
    ) {
        var token = ResolveSingleToken(process, tokens, tokenName);

        if (!string.IsNullOrEmpty(token.WaitingAtName)) {
            return new() { Process = process, Tokens = [token], Transitions = ImmutableArray<SchemataProcessTransition>.Empty };
        }

        var current = definition.FindElementByName(token.StateName);
        if (current is null) {
            throw new FailedPreconditionException(
                FlowResources.STATE_MACHINE_UNKNOWN_CURRENT_STATE,
                new Dictionary<string, string?> { ["state"] = token.StateName });
        }

        var matched = await ResolveAutoFlowAsync(definition, process, token, context, current, null);

        if (matched is null) {
            return new() { Process = process, Tokens = [token], Transitions = ImmutableArray<SchemataProcessTransition>.Empty };
        }

        var resolved = await ResolveTargetStateAsync(definition, process, token, context, matched.Target, null, ct);

        // Parking at an event-based gateway keeps the completed activity as the business state;
        // the gateway name only ever surfaces on WaitingAtName.
        if (resolved is { IsComplete: false, WaitingAtName: { } waiting }
         && resolved.StateName == waiting
         && definition.FindElementByName(waiting) is EventBasedGateway) {
            resolved = new(current.Name, waiting, false);
        }

        return ApplyResolved(process, token, resolved, current.Name, "Advance");
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<FlowTriggerTarget>> FindTriggerTargetsAsync(
        ProcessDefinition    definition,
        TProcess             process,
        IReadOnlyList<TToken> tokens,
        FlowExecutionContext context,
        IEventDefinition     trigger,
        CancellationToken    ct = default
    ) {
        ct.ThrowIfCancellationRequested();
        if (tokens.Count != 1 || tokens[0].CanonicalName is not { Length: > 0 } name) {
            return new([]);
        }

        List<FlowTriggerTarget>? matched = null;
        foreach (var caught in FlowResolver.ExternalCatches(definition, tokens[0])) {
            if (caught.Definition is { } declared && FlowEventMatcher.Matches(declared, trigger)) {
                (matched ??= []).Add(new(name, caught.Name, declared));
            }
        }

        return new(matched is null ? [] : matched);
    }

    /// <summary>Applies <paramref name="resolved" /> to the in-memory process and token, and returns a snapshot carrying one Move transition row for the handler to persist.</summary>
    private ProcessSnapshot ApplyResolved(
        SchemataProcess          process,
        SchemataProcessToken     token,
        TargetState              resolved,
        string?                  previousState,
        string                   eventName
    ) {
        TokenAggregator.ApplyAndAggregate(process, token, resolved, [token]);

        return new() {
            Process     = process,
            Tokens      = [token],
            Transitions = [
                TransitionFactory<TTransition>.New(
                process,
                token.CanonicalName,
                previousState,
                resolved.StateName,
                TransitionKind.Move,
                eventName),
            ],
        };
    }

    /// <summary>Resolves the target state, dispatching to FlowResolver but pre-handling gateway fall-through.</summary>
    private static async ValueTask<TargetState> ResolveTargetStateAsync(
        ProcessDefinition      definition,
        SchemataProcess        process,
        SchemataProcessToken   token,
        FlowExecutionContext   context,
        FlowElement            target,
        object?                payload,
        CancellationToken      ct,
        HashSet<FlowElement>?  visited = null
    ) {
        visited ??= [];
        if (target is ExclusiveGateway) {
            target = await ResolveExclusiveRouteAsync(definition, process, token, context, target, payload, visited);
            if (target is ExclusiveGateway blocked) {
                throw FlowDiagnostics.RequiresBpmnEngine(blocked, blocked.GetType().Name);
            }
        }

        RememberAutoFlowTarget(visited, target);
        if (target is ProcedureTaskBase procedure) {
            await FlowTaskInvocation.InvokeAsync(procedure, definition, process, token, context, payload, ct);
            var flow = await ResolveAutoFlowAsync(definition, process, token, context, procedure, payload);
            if (flow is null) {
                return new(procedure.Name, null, false);
            }

            return await ResolveTargetStateAsync(definition, process, token, context, flow.Target, payload, ct, visited);
        }

        switch (target) {
            case Activity activity:
                return new(activity.Name, null, false);
            case FlowEvent { Position: EventPosition.End } end:
                return new(end.Name, null, true);
            case FlowEvent { Position: EventPosition.IntermediateCatch } catchEvent:
                return new(catchEvent.Name, catchEvent.Name, false);
            case FlowEvent flowEvent: {
                var outgoing = definition.Flows.Where(sf => sf.Source == flowEvent).ToList();
                var flow = await ResolveConditionalFlowAsync(definition, process, token, context, flowEvent.Name, outgoing, payload);
                return flow is not null
                    ? await ResolveTargetStateAsync(definition, process, token, context, flow.Target, payload, ct, visited)
                    : new(flowEvent.Name, null, false);
            }
            case EventBasedGateway eventBasedGateway:
                return new(eventBasedGateway.Name, eventBasedGateway.Name, false);
            case Gateway unsupported:
                throw FlowDiagnostics.RequiresBpmnEngine(unsupported, unsupported.GetType().Name);
            default:
                throw new FailedPreconditionException(
                    FlowResources.STATE_MACHINE_UNKNOWN_TARGET,
                    new Dictionary<string, string?> { ["name"] = target.Name });
        }
    }

    private static async ValueTask<SequenceFlow?> ResolveAutoFlowAsync(
        ProcessDefinition     definition,
        SchemataProcess       process,
        SchemataProcessToken  token,
        FlowExecutionContext  context,
        FlowElement           source,
        object?               payload
    ) {
        if (source is EventBasedGateway) {
            return null;
        }

        var outgoing = definition.Flows.Where(sf => sf.Source == source).ToList();
        return await ResolveConditionalFlowAsync(definition, process, token, context, source.Name, outgoing, payload);
    }

    // A returned exclusive gateway is the first one whose outgoing conditions refused the route.
    private static async ValueTask<FlowElement> ResolveExclusiveRouteAsync(
        ProcessDefinition     definition,
        SchemataProcess       process,
        SchemataProcessToken  token,
        FlowExecutionContext  context,
        FlowElement           target,
        object?               payload,
        HashSet<FlowElement>  visited
    ) {
        while (target is ExclusiveGateway gateway) {
            RememberAutoFlowTarget(visited, gateway);
            var flow = await ResolveAutoFlowAsync(definition, process, token, context, gateway, payload);
            if (flow is null) {
                return gateway;
            }

            target = flow.Target;
        }

        return target;
    }

    private static void RememberAutoFlowTarget(HashSet<FlowElement> visited, FlowElement target) {
        if (!visited.Add(target)) {
            throw new FailedPreconditionException(
                FlowResources.STATE_MACHINE_CYCLIC_AUTO_FLOW,
                new Dictionary<string, string?> { ["name"] = target.Name });
        }
    }

    private static async ValueTask<SequenceFlow?> ResolveConditionalFlowAsync(
        ProcessDefinition         definition,
        SchemataProcess           process,
        SchemataProcessToken      token,
        FlowExecutionContext      context,
        string?                   currentState,
        IReadOnlyList<SequenceFlow> outgoing,
        object?                   payload
    ) {
        var condition = FlowResolver.BuildConditionContext(definition, token, currentState, context);
        condition.Process     = process;
        condition.TokenEntity = token;
        condition.Payload     = payload;

        SequenceFlow? fallback = null;
        foreach (var flow in outgoing) {
            if (flow.IsDefault) {
                fallback = flow;
                continue;
            }
            if (flow.Condition is null) {
                fallback ??= flow;
                continue;
            }

            if (await flow.Condition.Evaluate(condition)) {
                return flow;
            }
        }

        return fallback;
    }

    /// <summary>Rejects multi-token tokens; returns the unique one matching <paramref name="tokenName" /> or throws.</summary>
    private static SchemataProcessToken ResolveSingleToken(
        SchemataProcess                     process,
        IReadOnlyList<SchemataProcessToken> tokens,
        string?                             tokenName
    ) {
        if (tokens.Count == 0) {
            throw new FailedPreconditionException(
                FlowResources.PROCESS_TOKEN_NOT_FOUND,
                new Dictionary<string, string?> {
                    ["token"]   = tokenName ?? "(default)",
                    ["process"] = process.CanonicalName,
                });
        }

        if (tokens.Count > 1) {
            throw new FailedPreconditionException(
                FlowResources.PROCESS_TOKEN_AMBIGUOUS,
                new Dictionary<string, string?> { ["tokens"] = string.Join(", ", tokens.Select(t => t.CanonicalName)) });
        }

        var token = tokens[0];
        if (tokenName is not null && tokenName != token.CanonicalName) {
            throw new InvalidArgumentException(
                FlowResources.PROCESS_TOKEN_NOT_FOUND,
                new Dictionary<string, string?> {
                    ["token"]   = tokenName,
                    ["process"] = process.CanonicalName,
                });
        }

        return token;
    }

}
