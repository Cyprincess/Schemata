using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Models;
using Schemata.Dispatch;
using CompleteProcessRequest = Schemata.Flow.Foundation.Commands.CompleteActivityRequest;
using Schemata.Abstractions.Advisors;

namespace Schemata.Flow.Foundation;

/// <summary>
///     Handles process-instance activity-completion requests dispatched through the resource-method pipeline.
/// </summary>
public sealed class CompleteActivityHandler(IRequestExecutor executor)
    : IRequestHandler<CompleteActivityRequest, ProcessSnapshot>
{
    public async Task<ProcessSnapshot> HandleAsync(
        CompleteActivityRequest request,
        AdviceContext context,
        CancellationToken ct = default)
    {
        var canonicalName = request.CanonicalName
            ?? throw new InvalidOperationException("Instance method requires a target canonical name.");
        return await executor.ExecuteAsync<CompleteProcessRequest, ProcessSnapshot>(new(
            canonicalName, request.Token, request.Principal), context, ct);
    }
}
