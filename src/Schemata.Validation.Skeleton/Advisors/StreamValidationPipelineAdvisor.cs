using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Advice;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Advisors;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Validation.Skeleton.Advisors;

/// <summary>
///     Order constants for <see cref="StreamValidationPipelineAdvisor{TRequest, TItem}" />.
/// </summary>
public static class StreamValidationPipelineAdvisor
{
    /// <summary>Execution order aligned with the wrap pipeline validation stage.</summary>
    public const int DefaultOrder = Orders.Base + 30_000_000;
}

/// <summary>
///     Stream pipeline advisor that runs registered <see cref="IValidationAdvisor{T}" /> advisors
///     for <typeparamref name="TRequest" /> and throws <see cref="ValidationException" /> when blocked.
/// </summary>
public sealed class StreamValidationPipelineAdvisor<TRequest, TItem>(Operations operation)
    : IStreamPipelineAdvisor<TRequest, TItem> where TRequest : IStreamRequest<TItem>
{
    public int Order => StreamValidationPipelineAdvisor.DefaultOrder;

    public async IAsyncEnumerable<TItem> AdviseAsync(StreamExecutionContext context, TRequest request,
        StreamContinuation<TItem> next, [EnumeratorCancellation] CancellationToken ct) {
        var errors = new List<ErrorFieldViolation>();
        if (await Advisor.For<IValidationAdvisor<TRequest>>().RunAsync(context.Advice, operation, request, errors, ct) == AdviseResult.Block) {
            throw new ValidationException(errors);
        }
        await foreach (var item in next(ct).WithCancellation(ct)) yield return item;
    }
}
