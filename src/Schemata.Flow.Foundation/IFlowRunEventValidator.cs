#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation.Commands;

namespace Schemata.Flow.Foundation;

/// <summary>Validates an addressed event's registration in the Flow turn that consumes it.</summary>
public interface IFlowRunEventValidator
{
    ValueTask ValidateAsync(RunEventRequest request, FlowEventRegistration registration, IUnitOfWork unitOfWork, CancellationToken ct);
}
