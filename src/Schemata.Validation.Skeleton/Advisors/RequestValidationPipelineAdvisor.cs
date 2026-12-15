using System.Collections.Generic;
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
///     Order constants for <see cref="RequestValidationPipelineAdvisor{TRequest, TResponse}" />.
/// </summary>
public static class RequestValidationPipelineAdvisor
{
    /// <summary>Execution order aligned with the wrap pipeline validation stage.</summary>
    public const int DefaultOrder = Orders.Base + 30_000_000;
}

/// <summary>
///     Request pipeline advisor that runs registered <see cref="IValidationAdvisor{T}" /> advisors
///     for <typeparamref name="TRequest" /> and throws <see cref="ValidationException" /> when blocked.
/// </summary>
public sealed class RequestValidationPipelineAdvisor<TRequest, TResponse>(Operations operation)
    : IRequestPipelineAdvisor<TRequest, TResponse> where TRequest : IRequest<TResponse>
{
    public int Order => RequestValidationPipelineAdvisor.DefaultOrder;

    public async Task<TResponse> AdviseAsync(AdviceContext context, TRequest request,
        RequestHandlerContinuation<TResponse> next, CancellationToken ct) {
        var errors = new List<ErrorFieldViolation>();
        if (await Advisor.For<IValidationAdvisor<TRequest>>().RunAsync(context, operation, request, errors, ct) == AdviseResult.Block) {
            throw new ValidationException(errors);
        }
        return await next(ct);
    }
}
