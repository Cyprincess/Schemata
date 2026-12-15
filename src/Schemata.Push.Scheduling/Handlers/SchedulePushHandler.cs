using Schemata.Push.Scheduling.Runtime;
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Messaging.Skeleton;
using Schemata.Push.Scheduling.Commands;
using Schemata.Scheduling.Skeleton;
using Schemata.Abstractions.Advisors;

namespace Schemata.Push.Scheduling.Handlers;

/// <summary>
///     Handles <see cref="SchedulePushRequest" /> by persisting the dispatch through
///     <see cref="IScheduler" /> as a durable <see cref="PushDispatchJob" /> execution. The
///     resulting <see cref="Operation" /> is returned so the scheduled send is observed through
///     the standard <c>operations/{operation}</c> long-running-operation surface.
/// </summary>
internal sealed class SchedulePushHandler(IScheduler scheduler) : IRequestHandler<SchedulePushRequest, Operation>
{
    private const string SendMethod = "send";

    public async Task<Operation> HandleAsync(SchedulePushRequest request, AdviceContext context, CancellationToken ct = default) {
        var serializerOptions = context.ServiceProvider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var argsJson = JsonSerializer.Serialize(request.Context, serializerOptions);
        var uid      = Guid.NewGuid();

        // One-shot push dispatch is represented by the execution resource without a persistent job.
        var jobContext = new JobContext {
            ExecutionUid = uid,
            Method       = SendMethod,
            Subject      = request.Context.Subject,
            ArgsJson     = argsJson,
            StartTime    = request.At?.UtcDateTime,
        };

        var execution = await scheduler.TriggerAsync<PushDispatchJob>(jobContext, ct);

        return OperationMapper.FromExecution(execution);
    }
}