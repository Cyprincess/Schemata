using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;

namespace Schemata.Flow.Actor.Integration.Tests.Fixtures;

public sealed class PermissiveFlowCatchHandler(
    Func<FlowTransitionContext, CancellationToken, ValueTask>? arm
) : IFlowCatchHandler
{
    public bool Handles(FlowCatchKind kind) => kind == FlowCatchKind.Message;

    public ValueTask ArmAsync(FlowTransitionContext context, CancellationToken ct = default) =>
        arm?.Invoke(context, ct) ?? ValueTask.CompletedTask;
}