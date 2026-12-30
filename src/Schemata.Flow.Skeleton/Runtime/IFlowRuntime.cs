using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Skeleton.Runtime;

/// <summary>
///     Engine identity shared by every closed runtime registration, so the registry can verify that
///     the configured engine name resolves without knowing the host's entity types.
/// </summary>
public interface IFlowRuntime
{
    /// <summary>The unique name of this engine, used for keyed registration and lookup.</summary>
    string EngineName { get; }

    /// <summary>The execution features supported by this runtime.</summary>
    FlowRuntimeCapabilities Capabilities { get; }
}

/// <summary>
///     Pure runtime engine contract. Engines are registered keyed by <see cref="IFlowRuntime.EngineName" />
///     and called by the resource-method handlers. Engines do not load or persist state — handlers pass
///     the current process instance and live token set as inputs; engines compute the
///     post-operation <see cref="ProcessSnapshot" /> and return it for handlers to persist under
///     their unit of work.
/// </summary>
/// <typeparam name="TProcess">The persisted process entity type registered by the host.</typeparam>
/// <typeparam name="TToken">The persisted token entity type registered by the host.</typeparam>
/// <typeparam name="TTransition">The persisted transition entity type registered by the host.</typeparam>
public interface IFlowRuntime<TProcess, TToken, TTransition> : IFlowRuntime
    where TProcess : SchemataProcess
    where TToken : SchemataProcessToken
    where TTransition : SchemataProcessTransition
{

    /// <summary>
    ///     Creates the initial token by locating the <c>Start</c> event and following its outgoing
    ///     <see cref="SequenceFlow" />. The handler persists every entity in the returned snapshot.
    /// </summary>
    ValueTask<ProcessSnapshot> StartAsync(
        ProcessDefinition definition,
        TProcess          process,
        FlowExecutionContext context,
        CancellationToken ct = default
    );

    /// <summary>
    ///     Applies the selected catches to one live token. Pass the match records obtained from
    ///     <see cref="FindTriggerTargetsAsync" /> for the incoming trigger in the same graph and flow
    ///     turn, paired with the business payload bound for each catch. The engine verifies that each
    ///     selected catch matches the trigger before execution.
    ///     History uses the incoming trigger's name, which may differ from the declaration's. An engine
    ///     may consume multiple targets only for a parallel catch operation. Use
    ///     <see cref="FlowExecutionContext.RefuseTrigger" /> to throw the current catch's refusal
    ///     when its guards evaluate to false.
    /// </summary>
    ValueTask<ProcessSnapshot> TriggerAsync(
        ProcessDefinition    definition,
        TProcess             process,
        IReadOnlyList<TToken> tokens,
        FlowExecutionContext context,
        IEventDefinition     trigger,
        IReadOnlyList<(FlowTriggerTarget Target, object? Payload)> deliveries,
        CancellationToken    ct = default
    );

    /// <summary>
    ///     Auto-advances the addressed token by following unconditional or conditional outgoing
    ///     <see cref="SequenceFlow" />s. Returns the input snapshot semantics when the token is
    ///     suspended awaiting an external trigger.
    /// </summary>
    ValueTask<ProcessSnapshot> AdvanceAsync(
        ProcessDefinition     definition,
        TProcess              process,
        IReadOnlyList<TToken> tokens,
        FlowExecutionContext  context,
        string?               tokenName = null,
        CancellationToken     ct        = default
    );

    /// <summary>
    ///     Finds each live catch matching the trigger without evaluating guards. Each result carries
    ///     the addressed token, the actual graph element and its event declaration.
    /// </summary>
    ValueTask<IReadOnlyList<FlowTriggerTarget>> FindTriggerTargetsAsync(
        ProcessDefinition     definition,
        TProcess              process,
        IReadOnlyList<TToken> tokens,
        FlowExecutionContext  context,
        IEventDefinition      trigger,
        CancellationToken     ct = default
    );
}
