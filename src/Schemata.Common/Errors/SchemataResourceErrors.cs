using System;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Common.Errors;

/// <summary>
///     Factory for resource-themed Schemata exceptions. An <see cref="ErrorInfoDetail" />
///     provides a reason clients can use to distinguish failures that share a canonical status.
///     When the resource type is known, a <see cref="ResourceInfoDetail" /> identifies the
///     type and includes the canonical name if available. The
///     transport layer's central <c>EnsureLocalizedMessage</c> attaches the localized
///     message from the resx bundle, falling back from Reason to Status when the reason
///     has no dedicated entry.
/// </summary>
/// <remarks>
///     <para>
///         The exception's developer-facing <c>Message</c> is the English invariant from the
///         resx bundle. Resource identity, when available, is carried separately from the
///         message in <see cref="ResourceInfoDetail" />.
///     </para>
///     <para>
///         Per <seealso href="https://google.aip.dev/211">AIP-211</seealso>, the
///         <see cref="ResourceInfoDetail.Owner" /> field is left unset on <c>NOT_FOUND</c>
///         paths to avoid leaking existence; it is permitted on <c>PERMISSION_DENIED</c>
///         where existence is already acknowledged.
///     </para>
/// </remarks>
public static class SchemataResourceErrors
{
    private static readonly object ConditionalWriteConflictKey = new();

    /// <summary>
    ///     Builds a <see cref="NotFoundException" /> for a named resource of type
    ///     <typeparamref name="T" />. The <see cref="ResourceInfoDetail.Owner" /> field is
    ///     intentionally omitted (AIP-211).
    /// </summary>
    /// <typeparam name="T">The resource entity type.</typeparam>
    /// <param name="name">The canonical resource name, or <see langword="null" /> when unavailable.</param>
    /// <param name="description">Optional human-readable context.</param>
    /// <param name="reason">
    ///     Domain-specific reason. Defaults to <see cref="ErrorReasons.ResourceNotFound" />;
    ///     supply a more specific value when one is known.
    /// </param>
    /// <returns>The constructed exception, ready to <c>throw</c>.</returns>
    public static NotFoundException NotFound<T>(
        string? name        = null,
        string? description = null,
        string  reason      = ErrorReasons.ResourceNotFound) {
        return NotFound(typeof(T), name, description, reason);
    }

    /// <summary>
    ///     Non-generic overload used when the resource type is only known at runtime.
    /// </summary>
    /// <param name="type">The resource entity type.</param>
    /// <param name="name">The canonical resource name, or <see langword="null" /> when unavailable.</param>
    /// <param name="description">Optional human-readable context.</param>
    /// <param name="reason">Domain-specific reason; defaults to <see cref="ErrorReasons.ResourceNotFound" />.</param>
    public static NotFoundException NotFound(
        Type type,
        string?     name        = null,
        string?     description = null,
        string      reason      = ErrorReasons.ResourceNotFound) {
        var resource  = ResourceType(type);
        var exception = new NotFoundException { Details = [
                new ErrorInfoDetail { Reason = reason },
                new ResourceInfoDetail {
                    ResourceType = resource,
                    ResourceName = name,
                    Description  = description,
                },
            ],
        };
        return exception;
    }

    /// <summary>
    ///     Builds an <see cref="AlreadyExistsException" /> for a named resource of type
    ///     <typeparamref name="T" />.
    /// </summary>
    /// <typeparam name="T">The resource entity type.</typeparam>
    /// <param name="name">The canonical resource name of the conflicting resource.</param>
    /// <param name="description">Optional human-readable context.</param>
    /// <param name="reason">Domain-specific reason; defaults to <see cref="ErrorReasons.ResourceAlreadyExists" />.</param>
    /// <param name="innerException">Internal diagnostic cause, excluded from wire details.</param>
    public static AlreadyExistsException AlreadyExists<T>(
        string? name        = null,
        string? description = null,
        string  reason      = ErrorReasons.ResourceAlreadyExists,
        Exception? innerException = null) {
        return AlreadyExists(typeof(T), name, description, reason, innerException);
    }

    /// <summary>
    ///     Builds an <see cref="AlreadyExistsException" /> when the resource type is only known at runtime.
    /// </summary>
    /// <param name="type">The resource entity type.</param>
    /// <param name="name">The canonical resource name of the conflicting resource.</param>
    /// <param name="description">Optional human-readable context.</param>
    /// <param name="reason">Domain-specific reason; defaults to <see cref="ErrorReasons.ResourceAlreadyExists" />.</param>
    /// <param name="innerException">Internal diagnostic cause, excluded from wire details.</param>
    /// <returns>The constructed exception, ready to <c>throw</c>.</returns>
    public static AlreadyExistsException AlreadyExists(
        Type type,
        string?     name        = null,
        string?     description = null,
        string      reason      = ErrorReasons.ResourceAlreadyExists,
        Exception? innerException = null) {
        var resource  = ResourceType(type);
        var exception = new AlreadyExistsException(innerException: innerException) { Details = [
                new ErrorInfoDetail { Reason = reason },
                new ResourceInfoDetail {
                    ResourceType = resource,
                    ResourceName = name,
                    Description  = description,
                },
            ],
        };
        return exception;
    }

    /// <summary>
    ///     Builds a <see cref="FailedPreconditionException" /> for a named resource of type
    ///     <typeparamref name="T" />. Attaches a single
    ///     <see cref="PreconditionViolation" /> whose <see cref="PreconditionViolation.Subject" />
    ///     identifies the specific precondition (e.g.
    ///     <c>SOFT_DELETED</c>, <c>ETAG_MISMATCH</c>).
    /// </summary>
    /// <typeparam name="T">The resource entity type.</typeparam>
    /// <param name="name">The canonical resource name.</param>
    /// <param name="subject">The precondition subject identifier.</param>
    /// <param name="description">Optional human-readable context.</param>
    /// <param name="reason">Domain-specific reason; defaults to <see cref="ErrorReasons.PreconditionNotSatisfied" />.</param>
    public static FailedPreconditionException PreconditionFailed<T>(
        string? name        = null,
        string? subject     = null,
        string? description = null,
        string  reason      = ErrorReasons.PreconditionNotSatisfied) =>
        WithPreconditionDetails<T>(new FailedPreconditionException(), name, subject, description, reason);

    /// <summary>
    ///     Builds a rejection of a resource's business state transition with HTTP 400
    ///     and canonical <c>FAILED_PRECONDITION</c>.
    /// </summary>
    /// <typeparam name="T">The resource entity type.</typeparam>
    /// <param name="name">The canonical resource name.</param>
    /// <param name="subject">The precondition subject identifier.</param>
    /// <param name="description">The state rule that blocked the transition.</param>
    /// <param name="reason">The machine-readable reason the transition was rejected.</param>
    public static FailedPreconditionException InvalidTransition<T>(
        string? name, string subject, string description, string reason) =>
        WithPreconditionDetails<T>(FailedPreconditionException.InvalidTransition(), name, subject, description, reason);

    private static FailedPreconditionException WithPreconditionDetails<T>(
        FailedPreconditionException error, string? name, string? subject, string? description, string reason) {
        var resource = ResourceType(typeof(T));
        error.Details = [
            new ErrorInfoDetail { Reason = reason },
            new ResourceInfoDetail {
                ResourceType = resource,
                ResourceName = name,
                Description  = description,
            },
            new PreconditionFailureDetail {
                Violations = [
                    new() {
                        Type        = resource,
                        Subject     = subject,
                        Description = description,
                    },
                ],
            },
        ];
        return error;
    }

    /// <summary>
    ///     Standard PERMISSION_DENIED message template from AIP-211: the caller learns which
    ///     permission they lack while the message leaves existence ambiguous.
    /// </summary>
    public const string PermissionDeniedTemplate = "Permission '{0}' denied on resource '{1}' (or it might not exist).";

    /// <summary>
    ///     Builds a <see cref="PermissionDeniedException" /> for a named resource of type
    ///     <typeparamref name="T" />. The <paramref name="owner" /> field is propagated to
    ///     <see cref="ResourceInfoDetail.Owner" />, which discloses that the resource exists.
    ///     Supply it only where the caller is already entitled to know that; AIP-211 otherwise
    ///     recommends a message that leaves existence ambiguous.
    /// </summary>
    /// <typeparam name="T">The resource entity type.</typeparam>
    /// <param name="name">The canonical resource name.</param>
    /// <param name="owner">Optional canonical name of the resource owner.</param>
    /// <param name="description">Optional human-readable context.</param>
    /// <param name="reason">Domain-specific reason; defaults to <see cref="ErrorReasons.InsufficientPermission" />.</param>
    public static PermissionDeniedException PermissionDenied<T>(
        string? name        = null,
        string? owner       = null,
        string? description = null,
        string  reason      = ErrorReasons.InsufficientPermission) {
        return PermissionDenied(typeof(T), name, owner, description, reason);
    }

    /// <summary>
    ///     Builds a <see cref="PermissionDeniedException" /> when the resource type is only known at
    ///     runtime, carrying the same error details as the generic overload.
    /// </summary>
    /// <param name="type">The resource entity type.</param>
    /// <param name="name">The canonical resource name, when available.</param>
    /// <param name="owner">Optional canonical name of the resource owner.</param>
    /// <param name="description">Optional human-readable context.</param>
    /// <param name="reason">Domain-specific reason; defaults to <see cref="ErrorReasons.InsufficientPermission" />.</param>
    public static PermissionDeniedException PermissionDenied(
        Type    type,
        string? name        = null,
        string? owner       = null,
        string? description = null,
        string  reason      = ErrorReasons.InsufficientPermission) {
        var resource  = ResourceType(type);
        var exception = new PermissionDeniedException { Details = [
                new ErrorInfoDetail { Reason = reason },
                new ResourceInfoDetail {
                    ResourceType = resource,
                    ResourceName = name,
                    Owner        = owner,
                    Description  = description,
                },
            ],
        };
        return exception;
    }

    /// <summary>
    ///     Builds an <see cref="AbortedException" /> for a named resource of type
    ///     <typeparamref name="T" />. Use this when the abort is resource-themed; for
    ///     generic optimistic-concurrency errors prefer the
    ///     <see cref="AbortedException" /> constructor directly, which already attaches
    ///     <see cref="ErrorReasons.ConcurrencyMismatch" />.
    /// </summary>
    /// <typeparam name="T">The resource entity type.</typeparam>
    /// <param name="name">The canonical resource name.</param>
    /// <param name="description">Optional human-readable context.</param>
    /// <param name="reason">Domain-specific reason; defaults to <see cref="ErrorReasons.ConcurrencyMismatch" />.</param>
    public static AbortedException Aborted<T>(
        string? name        = null,
        string? description = null,
        string  reason      = ErrorReasons.ConcurrencyMismatch) {
        return Aborted(typeof(T), name, description, reason);
    }

    /// <summary>Builds a concurrency error for the resource identified by the persistence provider.</summary>
    public static AbortedException Aborted(
        Type type,
        string? name = null,
        string? description = null,
        string reason = ErrorReasons.ConcurrencyMismatch) {
        return new() {
            Details = [
                new ErrorInfoDetail { Reason = reason },
                new ResourceInfoDetail {
                    ResourceType = ResourceType(type),
                    ResourceName = name,
                    Description  = description,
                },
            ],
        };
    }

    /// <summary>Reports a stale version rejected by a conditional resource write.</summary>
    /// <param name="type">The resource type, when the provider identifies one.</param>
    /// <param name="name">The canonical resource name, when known.</param>
    public static AbortedException ConditionalWriteConflict(Type? type = null, string? name = null) {
        var error = type is null ? new AbortedException() : Aborted(type, name);
        error.Data[ConditionalWriteConflictKey] = null;
        return error;
    }

    /// <summary>
    ///     Identifies a provider-reported conditional write rejection. Rollback evidence is separate.
    /// </summary>
    public static bool IsConditionalWriteConflict(AbortedException error) =>
        error.Data.Contains(ConditionalWriteConflictKey);

    /// <summary>
    ///     Labels <paramref name="type" /> for <see cref="ResourceInfoDetail.ResourceType" />. Addressable
    ///     resources report their canonical singular; anything else reports its CLR name, so reporting an
    ///     error stays possible for a type that never declared a resource pattern.
    /// </summary>
    private static string ResourceType(Type type) {
        var descriptor = ResourceNameDescriptor.ForType(type);

        return descriptor.IsAddressable ? descriptor.Singular : type.Name;
    }
}
