using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Xunit;

namespace Schemata.Dispatch.Tests;

[Trait("Layer", "Unit")]
public sealed class PublicRequestFailureShould
{
    [Theory]
    [InlineData(404, "PERMISSION_DENIED", """{"Type":"permission_denied"}""")]
    [InlineData(403, "NOT_FOUND", """{"Type":"permission_denied"}""")]
    [InlineData(200, "NOT_FOUND", """{"Type":"schemata"}""")]
    [InlineData(409, "OK", """{"Type":"schemata"}""")]
    [InlineData(400, "FAILED_PRECONDITION", """{"Type":"failed_precondition","PreconditionViolations":[null]}""")]
    [InlineData(400, "FAILED_PRECONDITION", """{"Type":"failed_precondition","Metadata":[]}""")]
    public void Public_Projection_Rejects_Inconsistent_Or_Malformed_Domain_Failures(int code, string status, string details) {
        using var document = JsonDocument.Parse(details);
        Assert.Null(PublicRequestFailure.Decode(new(RequestFailureKinds.Domain, code, status, document.RootElement)));
    }

    [Fact]
    public void Public_Projection_Preserves_A_Generic_Error_Without_Diagnostic_Details() {
        var error = new SchemataException(409, "ABORTED", "private diagnostics") {
            Details = [
                new ErrorInfoDetail { Reason = "CHANGED", Domain = "inventory", Metadata = new() { ["Exact.Key"] = "v1" } },
                new ResourceInfoDetail { ResourceName = "products/widget" },
                new RequestInfoDetail { RequestId = "worker-id" },
            ],
        };
        error.Data["Debug"] = "private data";
        var projected = PublicRequestFailure.Encode(error);
        var decoded = PublicRequestFailure.Decode(projected);
        Assert.NotNull(decoded);
        Assert.Equal(409, decoded.Code);
        Assert.Equal("ABORTED", decoded.Status);
        var info = Assert.Single(decoded.Details!.OfType<ErrorInfoDetail>());
        Assert.Equal("CHANGED", info.Reason);
        Assert.Equal("inventory", info.Domain);
        Assert.Equal("v1", info.Metadata!["Exact.Key"]);
        Assert.Equal("products/widget", Assert.Single(decoded.Details!.OfType<ResourceInfoDetail>()).ResourceName);
        Assert.DoesNotContain("worker-id", projected.Details.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("private", projected.Details.GetRawText(), StringComparison.Ordinal);
    }

    private const long MaximumRetryTicks = 315_576_000_000L * TimeSpan.TicksPerSecond;

    [Theory]
    [InlineData(0L, true)]
    [InlineData(MaximumRetryTicks, true)]
    [InlineData(-1L, false)]
    [InlineData(MaximumRetryTicks + 1, false)]
    public void Public_Projection_Encodes_Only_Representable_Retry_Delays(long ticks, bool representable) {
        var delay = TimeSpan.FromTicks(ticks);
        var quota = new QuotaExceededException();
        quota.Details!.Add(new RetryInfoDetail { RetryDelay = delay });

        var encoded = PublicRequestFailure.Encode(quota);
        var decoded = Assert.IsType<QuotaExceededException>(PublicRequestFailure.Decode(encoded));
        if (representable) {
            Assert.Equal(delay, Assert.Single(decoded.Details!.OfType<RetryInfoDetail>()).RetryDelay);
        } else {
            Assert.False(encoded.Details.TryGetProperty("RetryDelayTicks", out _));
            Assert.Empty(decoded.Details!.OfType<RetryInfoDetail>());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Public_Projection_Preserves_Validation_Template_Arguments_And_Reason(bool custom) {
        const string name = "products/widget";
        const string locale = "fr";
        ErrorFieldViolation[] fields = [new() { Field = "name" }];
        var original = custom
            ? new ValidationException(fields, SchemataResources.INVALID_NAME, new Dictionary<string, string?> { ["name"] = name })
            : new ValidationException(fields);
        var originalInfo = Assert.Single(original.Details!.OfType<ErrorInfoDetail>());
        if (custom) {
            originalInfo.Reason = "INVALID_PRODUCT_NAME";
        }

        var decoded = Assert.IsType<ValidationException>(PublicRequestFailure.Decode(PublicRequestFailure.Encode(original)));
        var decodedInfo = Assert.Single(decoded.Details!.OfType<ErrorInfoDetail>());
        Assert.Equal(custom ? "INVALID_PRODUCT_NAME" : "VALIDATION_FAILED", decodedInfo.Reason);
        if (custom) {
            Assert.Equal(name, decodedInfo.Metadata!["name"]);
        }
        Assert.Equal(original.Message, decoded.Message);
        if (custom) {
            Assert.Contains(name, decoded.Message, StringComparison.Ordinal);
        }

        var expectedResponse = Assert.IsType<ErrorResponse>(original.CreateErrorResponse(locale: locale));
        var actualResponse = Assert.IsType<ErrorResponse>(decoded.CreateErrorResponse(locale: locale));
        var expectedText = Assert.Single(expectedResponse.Error!.Details!.OfType<LocalizedMessageDetail>());
        var actualText = Assert.Single(actualResponse.Error!.Details!.OfType<LocalizedMessageDetail>());
        Assert.Equal(locale, actualText.Locale);
        Assert.Equal(expectedText.Message, actualText.Message);
        Assert.NotEqual(decoded.Message, actualText.Message);
        if (custom) {
            Assert.Contains(name, actualText.Message!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Failure_Codec_Preserves_Quota_Violation_Metadata_And_Field_Localized_Messages() {
        var quota = new QuotaExceededException([
            new QuotaViolation {
                Subject          = "user:alice",
                Description      = "Requests limit exceeded",
                ApiService       = "quota.schemata.test",
                QuotaMetric      = "calls",
                QuotaId          = "requests-per-minute",
                QuotaDimensions  = new Dictionary<string, string>(StringComparer.Ordinal) { ["region"] = "us-east" },
                QuotaValue       = 100,
                FutureQuotaValue = 200,
            },
        ]);
        quota.Details ??= [];
        quota.Details.Add(new RetryInfoDetail { RetryDelay = TimeSpan.FromSeconds(15) });

        var encodedQuota = PublicRequestFailure.Encode(quota);
        var decodedQuota = Assert.IsType<QuotaExceededException>(PublicRequestFailure.Decode(encodedQuota));
        var violation    = Assert.Single(decodedQuota.Details!.OfType<QuotaFailureDetail>().Single().Violations!);
        Assert.Equal("user:alice", violation.Subject);
        Assert.Equal("Requests limit exceeded", violation.Description);
        Assert.Equal("quota.schemata.test", violation.ApiService);
        Assert.Equal("calls", violation.QuotaMetric);
        Assert.Equal("requests-per-minute", violation.QuotaId);
        Assert.Equal("us-east", violation.QuotaDimensions!["region"]);
        Assert.Equal(100, violation.QuotaValue);
        Assert.Equal(200, violation.FutureQuotaValue);
        Assert.Equal(TimeSpan.FromSeconds(15), decodedQuota.Details!.OfType<RetryInfoDetail>().Single().RetryDelay);

        var validation = new ValidationException([
            new ErrorFieldViolation {
                Field            = "product",
                Reason           = "REQUIRED",
                Description      = "Product is required.",
                LocalizedMessage = new LocalizedMessageDetail { Locale = "en-US", Message = "Enter a product." },
            },
        ]);

        var encodedValidation = PublicRequestFailure.Encode(validation);
        var decodedValidation = Assert.IsType<ValidationException>(PublicRequestFailure.Decode(encodedValidation));
        var field             = Assert.Single(decodedValidation.Details!.OfType<BadRequestDetail>().Single().FieldViolations!);
        Assert.Equal("product", field.Field);
        Assert.Equal("REQUIRED", field.Reason);
        Assert.Equal("Product is required.", field.Description);
        Assert.NotNull(field.LocalizedMessage);
        Assert.Equal("en-US", field.LocalizedMessage.Locale);
        Assert.Equal("Enter a product.", field.LocalizedMessage.Message);
    }
}
