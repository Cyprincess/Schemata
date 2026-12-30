#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Foundation.Handlers;

internal sealed class DefaultRunTimerHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>(
    FlowHandlerSupport<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource> support
)
    : IRequestHandler<RunTimerRequest, ProcessSnapshot>
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
    where TCompensation : SchemataProcessCompensation, new()
    where TParticipant : SchemataProcessParticipant, new()
    where TSource : SchemataProcessSource, new()
{
    public async Task<ProcessSnapshot> HandleAsync(RunTimerRequest request, AdviceContext context, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Trigger);

        if (string.IsNullOrWhiteSpace(request.ProcessCanonicalName)
         || string.IsNullOrWhiteSpace(request.Token)
         || string.IsNullOrWhiteSpace(request.Element)
         || string.IsNullOrWhiteSpace(request.Job)
         || request.ScheduleVersion == Guid.Empty
         || request.ExecutionUid == Guid.Empty) {
            throw FlowHandlerSupport<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>.StaleTimer(request);
        }

        return await support.TriggerTimerAsync(request, context, ct);
    }
}
