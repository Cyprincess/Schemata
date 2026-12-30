using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Models;
using Schemata.Dispatch;
using TerminateProcessCommand = Schemata.Flow.Foundation.Commands.TerminateProcessRequest;
using Schemata.Flow.Foundation.Commands;
using Schemata.Abstractions.Advisors;

namespace Schemata.Flow.Foundation;

/// <summary>
///     Handles process-instance termination requests dispatched through the resource-method pipeline.
/// </summary>
public sealed class TerminateProcessHandler(IRequestExecutor executor)
    : IRequestHandler<TerminateProcessResourceRequest, ProcessSnapshot>
{
    public async Task<ProcessSnapshot> HandleAsync(
        TerminateProcessResourceRequest request,
        AdviceContext context,
        CancellationToken ct = default)
    {
        var canonicalName = request.CanonicalName
            ?? throw new InvalidOperationException("Instance method requires a target canonical name.");
        return await executor.ExecuteAsync<TerminateProcessCommand, ProcessSnapshot>(new(canonicalName, request.Principal), context, ct);
    }
}
