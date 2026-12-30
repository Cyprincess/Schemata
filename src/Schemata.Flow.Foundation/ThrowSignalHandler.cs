using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Resource;
using Schemata.Flow.Skeleton.Models;
using Schemata.Dispatch;
using ThrowProcessSignalRequest = Schemata.Flow.Foundation.Commands.ThrowSignalRequest;
using Schemata.Abstractions.Advisors;

namespace Schemata.Flow.Foundation;

/// <summary>
///     Handles BPMN signal broadcast requests dispatched through the resource-method pipeline.
/// </summary>
public sealed class ThrowSignalHandler(IRequestExecutor executor)
    : IRequestHandler<ThrowSignalRequest, EmptyResourceResponse>
{
    public async Task<EmptyResourceResponse> HandleAsync(
        ThrowSignalRequest request,
        AdviceContext context,
        CancellationToken ct = default)
    {
        await executor.ExecuteAsync<ThrowProcessSignalRequest, IReadOnlyList<SignalDeliveryResult>>(
            new(request.SignalName, request.Payload, request.Token, request.Principal), context, ct);

        return new();
    }
}
