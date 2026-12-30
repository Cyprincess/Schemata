using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Advice;
using Schemata.Validation.Skeleton.Advisors;

namespace Schemata.Validation.Skeleton;

/// <summary>
///     Runs the registered validation advisors for one operation and throws the collected field violations.
/// </summary>
public static class ValidationHelper
{
    /// <summary>
    ///     Runs ordered validation advisors. An explicit <see cref="AdviseResult.Handle" /> owns
    ///     the outcome; otherwise a block or any accumulated violations fail validation.
    /// </summary>
    public static async Task<AdviseResult> ValidateAsync<TRequest>(
        AdviceContext     ctx,
        TRequest          request,
        Operations        operation,
        CancellationToken ct = default
    ) {
        var errors = new List<ErrorFieldViolation>();
        var result = await Advisor.For<IValidationAdvisor<TRequest>>().RunAsync(ctx, operation, request, errors, ct);
        if (result == AdviseResult.Block || (result != AdviseResult.Handle && errors.Count != 0)) {
            throw new ValidationException(errors);
        }

        return AdviseResult.Continue;
    }
}
