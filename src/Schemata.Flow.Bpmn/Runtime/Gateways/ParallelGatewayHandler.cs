#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.Skeleton.Utilities;

namespace Schemata.Flow.Bpmn.Runtime.Gateways;

/// <summary>
///     Encapsulates the parallel-gateway fork and join lifecycle. <see cref="BpmnEngine{TProcess,TToken,TTransition}" /> delegates to this
///     handler so the fan-out / fan-in mechanics stay out of the engine surface.
/// </summary>
/// <typeparam name="TProcess">The persisted process entity type registered by the host.</typeparam>
/// <typeparam name="TToken">The persisted token entity type registered by the host.</typeparam>
/// <typeparam name="TTransition">The persisted transition entity type registered by the host.</typeparam>
public static class ParallelGatewayHandler<TProcess, TToken, TTransition>
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
{
    private const string IncomingFlowKey = "$bpmn:parallel-incoming";

    internal static void RecordArrival(ProcessDefinition definition, ParallelGateway gateway, SequenceFlow flow, SchemataProcessToken token) {
        // The pinned definition also restores the order of anonymous sequence flows.
        var incoming = definition.Incoming(gateway);
        for (var index = 0; index < incoming.Count; index++) {
            if (ReferenceEquals(incoming[index], flow)) {
                token.Bookkeeping[IncomingFlowKey] = index;
                return;
            }
        }

        throw new InvalidOperationException("The sequence flow does not enter the parallel gateway.");
    }

    /// <summary>
    ///     Starts a process whose first flow target is a parallel fork: splits the incoming
    ///     token into one child per outgoing flow and records a Fork transition row.
    /// </summary>
    public static async ValueTask<ProcessSnapshot> StartIntoForkAsync(
        BpmnEngine<TProcess, TToken, TTransition>                engine,
        ProcessDefinition         definition,
        SchemataProcess           process,
        ParallelGateway           pg,
        Dictionary<string, int>     variables,
        FlowExecutionContext      execution,
        CancellationToken         ct = default
    ) {
        var outgoing = definition.Outgoing(pg).ToList();
        return await engine.SpawnFromGatewayAsync(definition, process, pg, outgoing, variables, TransitionKind.Fork, execution, ct);
    }

    /// <summary>
    ///     Forks the active token at a parallel gateway: completes the arriving token, records a
    ///     Fork transition, and spawns one child per outgoing flow.
    /// </summary>
    public static async ValueTask<ProcessSnapshot> ForkFromTokenAsync(
        BpmnEngine<TProcess, TToken, TTransition>                engine,
        ProcessDefinition         definition,
        SchemataProcess           process,
        SchemataProcessToken      token,
        List<SchemataProcessToken> working,
        ParallelGateway           pg,
        string?                   previousState,
        FlowExecutionContext      execution,
        CancellationToken         ct = default
    ) {
        var outgoing = definition.Outgoing(pg).ToList();
        return await engine.BranchFromTokenAsync(definition, process, token, working, pg, outgoing, previousState, TransitionKind.Fork, execution, ct);
    }

    /// <summary>
    ///     Joins an arriving token with the siblings already waiting at the parallel gateway.
    ///     Parks the token if not all incoming tokens have arrived; otherwise fires the join.
    /// </summary>
    public static async ValueTask<ProcessSnapshot> ArriveAtJoinAsync(
        BpmnEngine<TProcess, TToken, TTransition>                engine,
        ProcessDefinition         definition,
        SchemataProcess           process,
        SchemataProcessToken      token,
        List<SchemataProcessToken> working,
        ParallelGateway           pg,
        string?                   previousState,
        FlowExecutionContext      execution,
        CancellationToken         ct = default
    ) {
        var incomingCount = definition.Incoming(pg).Count;
        if (!token.Bookkeeping.TryGetValue(IncomingFlowKey, out var entered) || (uint)entered >= (uint)incomingCount) {
            throw new InvalidOperationException("The token has no incoming parallel sequence flow.");
        }

        var selected = new SchemataProcessToken?[incomingCount];
        selected[entered] = token;
        var count = 1;
        foreach (var sibling in working) {
            if (sibling.StateName == pg.Name && sibling.State is { } state && TokenStates.JoinCounted.Contains(state)
             && sibling.Bookkeeping.TryGetValue(IncomingFlowKey, out var index) && (uint)index < (uint)incomingCount
             && selected[index] is null && ProcessScopeMap.SameActivation(sibling, token, working)) {
                selected[index] = sibling;
                if (++count == incomingCount) break;
            }
        }

        if (count < incomingCount) {
            return engine.ParkAtGateway(process, token, working, pg, previousState, execution);
        }

        var consumed = new List<SchemataProcessToken>(incomingCount - 1);
        token.Bookkeeping.Remove(IncomingFlowKey);
        foreach (var sibling in selected) {
            if (sibling is not null && !ReferenceEquals(sibling, token)) {
                sibling.Bookkeeping.Remove(IncomingFlowKey);
                consumed.Add(sibling);
            }
        }

        return await engine.FireJoinAsync(definition, process, token, working, pg, consumed, previousState, execution, ct);
    }
}
