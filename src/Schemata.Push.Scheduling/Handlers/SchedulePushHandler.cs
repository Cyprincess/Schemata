using Schemata.Push.Scheduling.Runtime;
using System;
using System.Collections.Immutable;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton;
using Schemata.Push.Scheduling.Commands;
using Schemata.Scheduling.Skeleton;
using Schemata.Abstractions.Advisors;

namespace Schemata.Push.Scheduling.Handlers;

/// <summary>
///     Handles <see cref="SchedulePushRequest" /> by persisting the dispatch through
///     <see cref="IScheduler" /> as a durable <see cref="PushDispatchJob" /> execution. The
///     resulting <see cref="Operation" /> acknowledges scheduling. An invocation without a
///     scheduler sends immediately and returns the observed transport outcomes.
/// </summary>
internal sealed class SchedulePushHandler : IRequestHandler<SchedulePushRequest, PushSubmissionResult>
{
    private const string SendMethod = "send";

    public async Task<PushSubmissionResult> HandleAsync(SchedulePushRequest request, AdviceContext context, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var services = context.ServiceProvider;
        if (services.GetService<IScheduler>() is not { } scheduler) {
            services.GetService<ILogger<SchedulePushHandler>>()?.LogWarning(
                "Scheduling is unavailable; sending the push immediately.");
            var dispatcher = services.GetRequiredService<InProcessRequestDispatcher>();
            var results = await dispatcher.SendAsync<SendPushRequest, ImmutableArray<TransportResult>>(new(request.Context), ct);
            return new(null, results);
        }

        var serializerOptions = services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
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

        return new(OperationMapper.FromExecution(execution), []);
    }
}