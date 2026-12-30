using System;
using System.Collections.Generic;
using System.Linq;
using Schemata.Abstractions.Errors;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Abstractions.Exceptions;

/// <summary>
///     The system state blocks the operation.
/// </summary>
/// <remarks>
///     Both constructors and <see cref="InvalidTransition" /> carry the canonical status
///     <c>FAILED_PRECONDITION</c>. The constructors use HTTP 412; the factory uses HTTP 400
///     for a rejected business state transition, as required by
///     <seealso href="https://google.aip.dev/216#state-transition-methods">AIP-216</seealso>.
///     The default <see cref="ErrorInfoDetail.Reason" /> is
///     <see cref="SchemataResources.FAILED_PRECONDITION" />; specific failed predicates are
///     surfaced through <see cref="PreconditionViolation" /> entries supplied to the
///     violations overload.
/// </remarks>
public class FailedPreconditionException : SchemataException
{
    /// <summary>
    ///     Initializes a new <see cref="FailedPreconditionException" /> from a resx key. The
    ///     en-US-invariant message is rendered from
    ///     <see cref="SchemataResources" /> with the named arguments in
    ///     <paramref name="args" />; <paramref name="resourceKey" /> also becomes the
    ///     <see cref="ErrorInfoDetail.Reason" /> so the locale-aware response path can
    ///     rehydrate the localized message from the same template.
    /// </summary>
    /// <param name="resourceKey">
    ///     The <see cref="SchemataResources" /> data name. Defaults to
    ///     <see cref="SchemataResources.FAILED_PRECONDITION" />.
    /// </param>
    /// <param name="args">Optional named arguments substituted into the template.</param>
    /// <param name="innerException">Internal diagnostic cause; excluded from the error response envelope.</param>
    public FailedPreconditionException(
        string resourceKey = SchemataResources.FAILED_PRECONDITION,
        IReadOnlyDictionary<string, string?>? args = null,
        Exception? innerException = null
    ) : this(412, resourceKey, args, innerException) { }

    /// <summary>
    ///     Initializes a new <see cref="FailedPreconditionException" /> with a list of
    ///     <see cref="PreconditionViolation" /> entries packed into a
    ///     <see cref="PreconditionFailureDetail" />.
    /// </summary>
    /// <param name="violations">The preconditions that blocked the operation.</param>
    /// <param name="resourceKey">
    ///     The <see cref="SchemataResources" /> data name. Defaults to
    ///     <see cref="SchemataResources.FAILED_PRECONDITION" />.
    /// </param>
    /// <param name="args">Optional named arguments substituted into the template.</param>
    /// <param name="innerException">Internal diagnostic cause; excluded from the error response envelope.</param>
    public FailedPreconditionException(
        IEnumerable<PreconditionViolation> violations,
        string resourceKey = SchemataResources.FAILED_PRECONDITION,
        IReadOnlyDictionary<string, string?>? args = null,
        Exception? innerException = null
    ) : this(resourceKey, args, innerException) {
        Details ??= [];
        Details.Add(new PreconditionFailureDetail { Violations = violations.ToList() });
    }

    /// <summary>
    ///     Builds a business state rejection with HTTP 400 and canonical <c>FAILED_PRECONDITION</c>.
    /// </summary>
    /// <param name="resourceKey">The message resource key, also used as the error reason.</param>
    /// <param name="args">Optional named template arguments carried in the error metadata.</param>
    /// <param name="innerException">Internal diagnostic cause; excluded from the error response envelope.</param>
    public static FailedPreconditionException InvalidTransition(
        string resourceKey = SchemataResources.FAILED_PRECONDITION,
        IReadOnlyDictionary<string, string?>? args = null,
        Exception? innerException = null
    ) => new(400, resourceKey, args, innerException);

    private FailedPreconditionException(
        int code,
        string resourceKey,
        IReadOnlyDictionary<string, string?>? args,
        Exception? innerException
    ) : base(code, ErrorCodes.FailedPrecondition, LocalizedMessageFormatter.FormatInvariant(resourceKey, args), innerException) {
        Details = [new ErrorInfoDetail { Reason = resourceKey }];
        AttachMetadata(args);
    }
}
