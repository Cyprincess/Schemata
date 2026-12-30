using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Exceptions;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Dispatch;
using CorrelateProcessRequest = Schemata.Flow.Foundation.Commands.CorrelateMessageRequest;
using Schemata.Abstractions.Advisors;

namespace Schemata.Flow.Foundation.Handlers;

internal sealed class DefaultCorrelateMessageHandler<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource>(
    FlowHandlerSupport<TProcess, TToken, TTransition, TCompensation, TParticipant, TSource> support
)
    : IRequestHandler<CorrelateProcessRequest, ProcessSnapshot>
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
    where TCompensation : SchemataProcessCompensation, new()
    where TParticipant : SchemataProcessParticipant, new()
    where TSource : SchemataProcessSource, new()
{
    static DefaultCorrelateMessageHandler() {
        FlowLocalization.EnsureRegistered();
    }

    public async Task<ProcessSnapshot> HandleAsync(CorrelateProcessRequest request, AdviceContext context, CancellationToken ct = default) {
        var process      = await support.LoadProcessAsync(request.ProcessCanonicalName, ct);
        var registration = support.ResolveRegistration(process);
        var message = FlowEventMatcher.MessageNamed(request.MessageName);
        if (!registration.Definition.Messages.Any(declared => declared.Name == message.Name)
         && !registration.Definition.AllElements.OfType<FlowEvent>().Any(caught => FlowEventMatcher.Matches(caught.Definition, message))) {
            throw new InvalidArgumentException(
                FlowResources.PROCESS_MESSAGE_NOT_DEFINED,
                new Dictionary<string, string?> { ["name"] = request.MessageName }
            );
        }

        return await support.TriggerAddressedAsync(
            process,
            registration,
            support.ResolveEngine(registration),
            message,
            request.Payload,
            request.Token,
            resolveTarget: true,
            request.Principal,
            context,
            ct);
    }
}
