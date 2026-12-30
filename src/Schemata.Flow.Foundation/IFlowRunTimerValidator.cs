#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation.Commands;

namespace Schemata.Flow.Foundation;

/// <summary>Validates an internal timer firing's durable schedule binding in the Flow turn that consumes it.</summary>
public interface IFlowRunTimerValidator
{
    ValueTask ValidateAsync(RunTimerRequest request, IUnitOfWork unitOfWork, CancellationToken ct);
}
