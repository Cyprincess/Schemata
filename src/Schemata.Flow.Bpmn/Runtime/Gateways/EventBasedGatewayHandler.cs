using System.Collections.Generic;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;

namespace Schemata.Flow.Bpmn.Runtime.Gateways;

/// <summary>
///     Parks a token arriving at an event-based gateway until a catch is selected.
/// </summary>
/// <typeparam name="TProcess">The persisted process entity type registered by the host.</typeparam>
/// <typeparam name="TToken">The persisted token entity type registered by the host.</typeparam>
/// <typeparam name="TTransition">The persisted transition entity type registered by the host.</typeparam>
public static class EventBasedGatewayHandler<TProcess, TToken, TTransition>
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
{
    /// <summary>
    ///     Parks the arriving token at the event-based gateway: sets the token to Waiting,
    ///     records an Advance transition, and recomputes the aggregate state.
    /// </summary>
    public static ProcessSnapshot ArriveAtGateway(
        SchemataProcess            process,
        SchemataProcessToken       token,
        List<SchemataProcessToken> working,
        EventBasedGateway          eb,
        string?                    previousState,
        FlowExecutionContext       execution
    ) {
        var parked = previousState ?? eb.Name;
        var arrivalTransition = BpmnEngine<TProcess, TToken, TTransition>.NewTransition(
            process,
            token.CanonicalName,
            previousState,
            parked,
            TransitionKind.Move,
            "Advance");

        token.State         = "Waiting";
        token.StateName     = parked;
        token.WaitingAtName = eb.Name;

        BpmnEngine<TProcess, TToken, TTransition>.ApplyAggregateState(process, working);

        return BpmnEngine<TProcess, TToken, TTransition>.Snapshot(process, working, [arrivalTransition], execution);
    }
}
