using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.Skeleton.Utilities;
using Schemata.Flow.Skeleton;

namespace Schemata.Flow.Bpmn.Runtime.SubProcesses;

/// <summary>
///     Executes BPMN <see cref="EventSubProcess" /> trigger semantics. Uses the same scoped-token
///     completion model as embedded sub-processes, but it creates the handler token directly in
///     the event sub-process scope because the non-interrupting boundary helper intentionally
///     keeps spawned siblings in the host token's scope.
/// </summary>
/// <typeparam name="TProcess">The persisted process entity type registered by the host.</typeparam>
/// <typeparam name="TToken">The persisted token entity type registered by the host.</typeparam>
/// <typeparam name="TTransition">The persisted transition entity type registered by the host.</typeparam>
public sealed class EventSubProcessExecutor<TProcess, TToken, TTransition>
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
{
    static EventSubProcessExecutor() {
        FlowLocalization.EnsureRegistered();
    }

    internal static IEnumerable<(EventSubProcess Process, FlowEvent Start, string Scope)> FindMatches(
        SchemataProcess process, SchemataProcessToken addressed, ProcessScopeMap scopeMap, Func<FlowEvent, bool> matches
    ) {
        foreach (var scopeName in scopeMap.ScopeChain(process, addressed.ScopeName)) {
            var matched = false;
            foreach (var candidate in scopeMap.EventSubProcessesInScope(scopeName)) {
                foreach (var child in candidate.Children) {
                    if (child is FlowEvent { Position: EventPosition.Start } start && matches(start)) {
                        matched = true;
                        yield return (candidate, start, scopeName);
                    }
                }
            }

            if (matched) yield break;
        }
    }

    internal static async ValueTask<ProcessSnapshot> FireAsync(
        BpmnEngine<TProcess, TToken, TTransition>                    engine,
        ProcessDefinition             definition,
        SchemataProcess               process,
        SchemataProcessToken          addressed,
        List<SchemataProcessToken>    working,
        EventSubProcess               eventSubProcess,
        FlowEvent                     start,
        string                        parentScopeName,
        IEventDefinition              trigger,
        object?                       payload,
        ProcessScopeMap               scopeMap,
        FlowExecutionContext          execution,
        CancellationToken             ct
    ) {
        var outgoing = eventSubProcess.ChildFlows.Where(f => f.Source == start).ToList();
        if (outgoing.Count != 1) {
            throw new FailedPreconditionException(
                FlowResources.STATE_MACHINE_START_EVENT_OUTGOING,
                new Dictionary<string, string?> { ["name"] = eventSubProcess.Name });
        }

        var variables = new Dictionary<string, int>(addressed.Bookkeeping, StringComparer.Ordinal);
        var route = await engine.ResolveCatchRouteAsync(definition, start, addressed, variables, execution, process, trigger, payload);
        var transitions = new List<SchemataProcessTransition>();
        if (start.Interrupting) {
            foreach (var token in scopeMap.ParentScopeTokens(process, working, parentScopeName, addressed).ToList()) {
                token.State                 = "Cancelled";
                token.WaitingAtName         = null;
                token.CurrentCallActivation = null;

                transitions.Add(BpmnEngine<TProcess, TToken, TTransition>.NewTransition(
                    process,
                    token.CanonicalName,
                    token.StateName,
                    eventSubProcess.Name,
                    TransitionKind.Cancel,
                    trigger.Name));
            }
        }

        var child = NewEventSubProcessToken(process, eventSubProcess, addressed, new(route.Target.Name, null, false));
        await execution.CreateTokenAsync(child, ct);
        working.Add(child);
        var resolved = await engine.ResolveCatchDownstreamAsync(definition, route, child, variables, execution, working, process, payload, ct);
        BpmnEngine<TProcess, TToken, TTransition>.ApplyResolvedToToken(child, resolved);

        transitions.Add(BpmnEngine<TProcess, TToken, TTransition>.NewTransition(
            process,
            child.CanonicalName,
            eventSubProcess.Name,
            resolved.StateName,
            TransitionKind.Spawn,
            trigger.Name));

        BpmnEngine<TProcess, TToken, TTransition>.ApplyAggregateState(process, working);
        return BpmnEngine<TProcess, TToken, TTransition>.Snapshot(process, working, transitions, execution);
    }

    private static TToken NewEventSubProcessToken(
        SchemataProcess       process,
        EventSubProcess       eventSubProcess,
        SchemataProcessToken  addressed,
        TargetState resolved
    ) {
        var token = TokenFactory<TProcess, TToken>.NewChildToken((TProcess)process, resolved, (TToken)addressed);
        token.ScopeName = eventSubProcess.Name;
        token.Bookkeeping = new(addressed.Bookkeeping);
        return token;
    }

}
