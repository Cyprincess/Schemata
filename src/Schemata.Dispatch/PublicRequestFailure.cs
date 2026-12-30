using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Dispatch;

/// <summary>Projects allowlisted public errors without their diagnostic exception data.</summary>
public static class PublicRequestFailure
{
    private static readonly JsonSerializerOptions DetailsOptions = new() {
        MaxDepth            = 16,
        DictionaryKeyPolicy = null,
    };

    public static RequestFailure Encode(SchemataException error) {
        ArgumentNullException.ThrowIfNull(error);
        var typeTag = error switch {
            ValidationException         => "validation",
            InvalidArgumentException    => "invalid_argument",
            NotFoundException           => "not_found",
            AlreadyExistsException      => "already_exists",
            AbortedException            => "aborted",
            FailedPreconditionException => "failed_precondition",
            PermissionDeniedException   => "permission_denied",
            UnauthenticatedException    => "unauthenticated",
            QuotaExceededException      => "quota_exceeded",
            NoContentException          => "no_content",
            _                           => "schemata",
        };

        var errorInfo = error.Details?.OfType<ErrorInfoDetail>().FirstOrDefault();
        var reason    = errorInfo?.Reason;
        var domain    = errorInfo?.Domain ?? error.Domain;
        var metadata  = errorInfo?.Metadata is { Count: > 0 } meta
            ? new Dictionary<string, string>(meta, StringComparer.Ordinal)
            : null;

        List<WireFieldViolation>?        fieldViolations        = null;
        List<WirePreconditionViolation>? preconditionViolations = null;
        List<WireQuotaViolation>?        quotaViolations        = null;
        WireResourceInfo?                resourceInfo           = null;
        long?                            retryDelayTicks        = null;

        if (error.Details is { } details) {
            for (var i = 0; i < details.Count; i++) {
                switch (details[i]) {
                    case BadRequestDetail { FieldViolations: { Count: > 0 } fv }:
                        fieldViolations ??= [];
                        for (var j = 0; j < fv.Count; j++) {
                            var v = fv[j];
                            var localized = v.LocalizedMessage is { } lm
                                ? new WireLocalizedMessage(lm.Locale, lm.Message)
                                : null;
                            fieldViolations.Add(new WireFieldViolation(v.Field, v.Reason, v.Description, localized));
                        }

                        break;

                    case PreconditionFailureDetail { Violations: { Count: > 0 } pv }:
                        preconditionViolations ??= [];
                        for (var j = 0; j < pv.Count; j++) {
                            var v = pv[j];
                            preconditionViolations.Add(new WirePreconditionViolation(v.Type, v.Subject, v.Description));
                        }

                        break;

                    case QuotaFailureDetail { Violations: { Count: > 0 } qv }:
                        quotaViolations ??= [];
                        for (var j = 0; j < qv.Count; j++) {
                            var v = qv[j];
                            var dimensions = v.QuotaDimensions is { Count: > 0 } dims
                                ? new Dictionary<string, string>(dims, StringComparer.Ordinal)
                                : null;
                            quotaViolations.Add(new WireQuotaViolation(
                                v.Subject,
                                v.Description,
                                v.ApiService,
                                v.QuotaMetric,
                                v.QuotaId,
                                dimensions,
                                v.QuotaValue,
                                v.FutureQuotaValue));
                        }

                        break;

                    case ResourceInfoDetail ri:
                        resourceInfo ??= new WireResourceInfo(ri.ResourceType, ri.ResourceName, ri.Owner, ri.Description);
                        break;

                    case RetryInfoDetail retry when RetryInfoDetail.IsRepresentable(retry.RetryDelay):
                        retryDelayTicks ??= retry.RetryDelay?.Ticks;
                        break;
                }
            }
        }

        var payload = new DomainFailurePayload(
            typeTag,
            domain,
            reason,
            metadata,
            fieldViolations,
            preconditionViolations,
            quotaViolations,
            resourceInfo,
            retryDelayTicks,
            error is ValidationException validation ? validation.ResourceKey : null);

        return new RequestFailure(
            RequestFailureKinds.Domain,
            error.Code,
            error.Status,
            JsonSerializer.SerializeToElement(payload, DetailsOptions));
    }

    public static SchemataException? Decode(RequestFailure failure) {
        ArgumentNullException.ThrowIfNull(failure);

        if (!string.Equals(failure.Kind, RequestFailureKinds.Domain, StringComparison.Ordinal)
         || failure.Details.ValueKind != JsonValueKind.Object) {
            return null;
        }

        DomainFailurePayload? payload;
        try {
            payload = failure.Details.Deserialize<DomainFailurePayload>(DetailsOptions);
        } catch (JsonException) {
            return null;
        }

        if (payload is null
         || payload.FieldViolations?.Any(v => v is null) == true
         || payload.PreconditionViolations?.Any(v => v is null) == true
         || payload.QuotaViolations?.Any(v => v is null) == true) {
            return null;
        }

        var retryDelay = payload.RetryDelayTicks is { } ticks ? TimeSpan.FromTicks(ticks) : (TimeSpan?)null;
        if (retryDelay is not null && !RetryInfoDetail.IsRepresentable(retryDelay)) {
            return null;
        }

        IReadOnlyDictionary<string, string?>? args = payload.Metadata is { Count: > 0 } m
            ? m.ToDictionary(kv => kv.Key, kv => (string?)kv.Value, StringComparer.Ordinal)
            : null;

        var fields = payload.FieldViolations?.Select(v => new ErrorFieldViolation {
            Field            = v.Field,
            Reason           = v.Reason,
            Description      = v.Description,
            LocalizedMessage = v.LocalizedMessage is { } lm
                ? new LocalizedMessageDetail { Locale = lm.Locale, Message = lm.Message }
                : null,
        }).ToList();

        var preconditions = payload.PreconditionViolations?.Select(v => new PreconditionViolation {
            Type        = v.Type,
            Subject     = v.Subject,
            Description = v.Description,
        }).ToList();

        var quotas = payload.QuotaViolations?.Select(v => new QuotaViolation {
            Subject          = v.Subject,
            Description      = v.Description,
            ApiService       = v.ApiService,
            QuotaMetric      = v.QuotaMetric,
            QuotaId          = v.QuotaId,
            QuotaDimensions  = v.QuotaDimensions is { Count: > 0 } dims
                ? new Dictionary<string, string>(dims, StringComparer.Ordinal)
                : null,
            QuotaValue       = v.QuotaValue,
            FutureQuotaValue = v.FutureQuotaValue,
        }).ToList();

        SchemataException? exception = payload.Type switch {
            "validation" => new ValidationException(
                fields ?? [],
                payload.MessageResourceKey ?? SchemataResources.VALIDATION_ERROR,
                args),
            "invalid_argument" => new InvalidArgumentException(
                payload.Reason ?? SchemataResources.INVALID_ARGUMENT,
                args),
            "not_found" => new NotFoundException(
                payload.Reason ?? SchemataResources.NOT_FOUND,
                args),
            "already_exists" => new AlreadyExistsException(
                payload.Reason ?? SchemataResources.ALREADY_EXISTS,
                args),
            "aborted" => new AbortedException(
                payload.Reason ?? SchemataResources.CONCURRENCY_MISMATCH,
                args),
            "failed_precondition" when failure.Code == 400 => FailedPreconditionException.InvalidTransition(
                payload.Reason ?? SchemataResources.FAILED_PRECONDITION, args),
            "failed_precondition" when failure.Code == 412 => new FailedPreconditionException(
                payload.Reason ?? SchemataResources.FAILED_PRECONDITION, args),
            "permission_denied" => new PermissionDeniedException(
                payload.Reason ?? SchemataResources.PERMISSION_DENIED,
                args),
            "unauthenticated" => new UnauthenticatedException(
                payload.Reason ?? SchemataResources.UNAUTHENTICATED,
                args),
            "quota_exceeded" => quotas is { Count: > 0 }
                ? new QuotaExceededException(quotas, payload.Reason ?? SchemataResources.RESOURCE_EXHAUSTED, args)
                : new QuotaExceededException(payload.Reason ?? SchemataResources.RESOURCE_EXHAUSTED, args),
            "no_content" => new NoContentException(),
            "schemata" when failure.Code is >= 400 and <= 599
                         && (failure.Status is null || !string.IsNullOrWhiteSpace(failure.Status) && failure.Status != ErrorCodes.Ok) => new RemoteDomainException(
                failure.Code,
                failure.Status,
                payload.Domain,
                payload.Reason,
                args),
            _ => null,
        };

        if (exception is null
         || exception.Code != failure.Code
         || !string.Equals(exception.Status, failure.Status, StringComparison.Ordinal)) {
            return null;
        }

        if (exception is NoContentException) {
            return exception;
        }

        exception.Details ??= [];

        if (exception.Details.OfType<ErrorInfoDetail>().FirstOrDefault() is { } info) {
            if (payload.Domain is not null) {
                info.Domain = payload.Domain;
            }
            if (exception is ValidationException && payload.Reason is not null) {
                info.Reason = payload.Reason;
            }
        }

        if (fields is { Count: > 0 } && !exception.Details.Any(d => d is BadRequestDetail)) {
            exception.Details.Add(new BadRequestDetail { FieldViolations = fields });
        }

        if (preconditions is { Count: > 0 } && !exception.Details.Any(d => d is PreconditionFailureDetail)) {
            exception.Details.Add(new PreconditionFailureDetail { Violations = preconditions });
        }

        if (quotas is { Count: > 0 } && !exception.Details.Any(d => d is QuotaFailureDetail)) {
            exception.Details.Add(new QuotaFailureDetail { Violations = quotas });
        }

        if (payload.ResourceInfo is { } ri) {
            exception.Details.Add(new ResourceInfoDetail {
                ResourceType = ri.ResourceType,
                ResourceName = ri.ResourceName,
                Owner        = ri.Owner,
                Description  = ri.Description,
            });
        }

        if (retryDelay is { } delay) {
            exception.Details.Add(new RetryInfoDetail { RetryDelay = delay });
        }

        return exception;
    }

    private sealed class RemoteDomainException : SchemataException
    {
        private readonly string? _domain;

        public RemoteDomainException(
            int                                   code,
            string?                               status,
            string?                               domain,
            string?                               reason,
            IReadOnlyDictionary<string, string?>? args
        ) : base(
            code,
            status,
            reason is not null ? LocalizedMessageFormatter.FormatInvariant(reason, args) : null) {
            _domain = domain;
            if (reason is not null || domain is not null || args is { Count: > 0 }) {
                Details = [new ErrorInfoDetail { Reason = reason ?? status, Domain = domain }];
                AttachMetadata(args);
            }
        }

        public override string? Domain => _domain ?? base.Domain;
    }

    private sealed record DomainFailurePayload(
        string                           Type,
        string?                          Domain,
        string?                          Reason,
        Dictionary<string, string>?      Metadata,
        List<WireFieldViolation>?        FieldViolations,
        List<WirePreconditionViolation>? PreconditionViolations,
        List<WireQuotaViolation>?        QuotaViolations,
        WireResourceInfo?                ResourceInfo,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        long?                            RetryDelayTicks,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string?                          MessageResourceKey
    );

    private sealed record WireLocalizedMessage(string? Locale, string? Message);

    private sealed record WireFieldViolation(string? Field, string? Reason, string? Description, WireLocalizedMessage? LocalizedMessage);

    private sealed record WirePreconditionViolation(string? Type, string? Subject, string? Description);

    private sealed record WireQuotaViolation(
        string?                     Subject,
        string?                     Description,
        string?                     ApiService,
        string?                     QuotaMetric,
        string?                     QuotaId,
        Dictionary<string, string>? QuotaDimensions,
        long?                       QuotaValue,
        long?                       FutureQuotaValue
    );

    private sealed record WireResourceInfo(string? ResourceType, string? ResourceName, string? Owner, string? Description);
}
