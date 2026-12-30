using System.Threading;
using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Dispatch;
using StartProcessCommand = Schemata.Flow.Foundation.Commands.StartProcessRequest;
using Schemata.Abstractions.Advisors;

namespace Schemata.Flow.Foundation;

/// <summary>
///     Handles process-instance start requests dispatched through the resource-method pipeline.
/// </summary>
public sealed class FlowStartProcessHandler(
    IRequestExecutor executor,
    FlowSourceLoader sources)
    : IRequestHandler<StartProcessInstanceRequest, SchemataProcess>
{
    public async Task<SchemataProcess> HandleAsync(
        StartProcessInstanceRequest request,
        AdviceContext context,
        CancellationToken ct = default)
    {
        var principal = request.Principal;

        var options = new StartProcessOptions {
            DefinitionVersion = request.DefinitionVersion,
            DisplayName    = request.DisplayName,
            Description    = request.Description,
            IdempotencyKey = request.IdempotencyKey,
        };

        if (string.IsNullOrWhiteSpace(request.Source)) {
            var started = await executor.ExecuteAsync<StartProcessCommand, SchemataProcess>(new(
                request.DefinitionName,
                Source: null,
                SourceType: null,
                SourceCanonicalName: null,
                options,
                principal), context, ct);
            return started;
        }

        var command = await sources.CreateRequestAsync(
            request.DefinitionName, request.Source, options, principal, ct);
        var process = await executor.ExecuteAsync<StartProcessCommand, SchemataProcess>(command, context, ct);
        return process;
    }
}
