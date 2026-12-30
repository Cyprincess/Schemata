using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Validation.Skeleton.Advisors;

/// <summary>
///     Order constants for <see cref="AdviceValidationErrors{T}" />.
/// </summary>
public static class AdviceValidationErrors
{
    /// <summary>
    ///     The default execution order for this advisor, running after validation advisors at
    ///     <see cref="Orders.Base" />.
    /// </summary>
    public const int DefaultOrder = Orders.Base + 10_000_000;
}

/// <summary>
///     Optional ordered checkpoint that blocks further advisors once validation errors have been accumulated.
/// </summary>
/// <typeparam name="T">The type being validated.</typeparam>
/// <remarks>
///     Runs at <see cref="AdviceValidationErrors.DefaultOrder" /> and returns
///     <see cref="AdviseResult.Block" /> if the errors list is non-empty, preventing further processing.
/// </remarks>
public sealed class AdviceValidationErrors<T> : IValidationAdvisor<T>
{
    #region IValidationAdvisor<T> Members

    public int Order => AdviceValidationErrors.DefaultOrder;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext              ctx,
        Operations                 operation,
        T                          request,
        IList<ErrorFieldViolation> errors,
        CancellationToken          ct = default
    ) {
        return Task.FromResult(errors.Count == 0 ? AdviseResult.Continue : AdviseResult.Block);
    }

    #endregion
}
