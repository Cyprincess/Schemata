using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;

namespace Schemata.Flow.StateMachine.Tests;

internal static class StateMachineTriggerExtensions
{
    internal static async ValueTask<ProcessSnapshot> DeliverAsync(
        this StateMachineEngine engine, ProcessDefinition definition, SchemataProcess process,
        IReadOnlyList<SchemataProcessToken> tokens, FlowExecutionContext context, IEventDefinition trigger,
        object? payload, CancellationToken ct = default
    ) {
        var targets = await engine.FindTriggerTargetsAsync(definition, process, tokens, context, trigger, ct);
        return await engine.TriggerAsync(definition, process, tokens, context, trigger,
            targets.Select(target => (target, payload)).ToArray(), ct);
    }
}
