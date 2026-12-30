using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Abstractions.Tests.Exceptions;

public class SchemataExceptionShould
{
    [Fact]
    public void Default_Exceptions_Keep_Their_Invariant_Messages_Under_A_NonEnglish_Ui_Culture() {
        var previous = CultureInfo.CurrentUICulture;
        try {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");

            Assert.Equal("The requested resource was not found.", new NotFoundException().Message);
            Assert.Equal("The resource already exists.", new AlreadyExistsException().Message);
            Assert.Equal("You do not have permission to perform this action.", new PermissionDeniedException().Message);
            Assert.Equal("A concurrency conflict occurred while saving to the database.", new AbortedException().Message);
            Assert.Equal("The request cannot be executed in the current system state.", new FailedPreconditionException().Message);
        } finally {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void CreateErrorResponse_NullLocale_DoesNotAttachLocalizedMessage() {
        var exception = BuildException(SchemataResources.NOT_FOUND);

        var details = GetDetails(exception.CreateErrorResponse("rid", locale: null));

        Assert.DoesNotContain(details, d => d is LocalizedMessageDetail);
    }

    [Fact]
    public void CreateErrorResponse_EmptyLocale_DoesNotAttachLocalizedMessage() {
        var exception = BuildException(SchemataResources.NOT_FOUND);

        var details = GetDetails(exception.CreateErrorResponse("rid", locale: ""));

        Assert.DoesNotContain(details, d => d is LocalizedMessageDetail);
    }

    [Fact]
    public void CreateErrorResponse_UnknownReasonAndUnknownStatus_DoesNotAttachLocalizedMessage() {
        // EnsureLocalizedMessage falls back from Reason to Status when the reason has no resx
        // entry; both must miss before localization is skipped.
        var exception = new SchemataException(404, "STATUS_THAT_DOES_NOT_EXIST_IN_RESX") {
            Details = [new ErrorInfoDetail { Reason = "REASON_THAT_DOES_NOT_EXIST_IN_RESX" }],
        };

        var details = GetDetails(exception.CreateErrorResponse(locale: "en-US"));

        Assert.DoesNotContain(details, d => d is LocalizedMessageDetail);
    }

    [Fact]
    public void CreateErrorResponse_UnknownReason_FallsBackToStatusResx() {
        // Reason is absent from resx but Status (NOT_FOUND) is, so the fallback path
        // resolves the localized message from the status entry.
        var exception = BuildException("REASON_THAT_DOES_NOT_EXIST_IN_RESX");

        var details = GetDetails(exception.CreateErrorResponse(locale: "en-US"));

        var localized = Assert.Single(details.OfType<LocalizedMessageDetail>());
        Assert.Equal("en-US", localized.Locale);
        Assert.Equal("The requested resource was not found.", localized.Message);
    }

    [Fact]
    public void CreateErrorResponse_AlreadyContainsLocalizedMessage_DoesNotOverwrite() {
        var exception = new SchemataException(404, ErrorCodes.NotFound) {
            Details = [
                new ErrorInfoDetail { Reason = SchemataResources.NOT_FOUND },
                new LocalizedMessageDetail { Locale = "en-US", Message = "preset value" },
            ],
        };

        var details = GetDetails(exception.CreateErrorResponse(locale: "en-US"));

        var localized = details.OfType<LocalizedMessageDetail>().ToList();
        var single    = Assert.Single(localized);
        Assert.Equal("en-US", single.Locale);
        Assert.Equal("preset value", single.Message);
    }

    [Fact]
    public void CreateErrorResponse_InvalidLocale_DoesNotAttachLocalizedMessage() {
        var exception = BuildException(SchemataResources.NOT_FOUND);

        var details = GetDetails(exception.CreateErrorResponse(locale: "this-is-not-a-locale!"));

        Assert.DoesNotContain(details, d => d is LocalizedMessageDetail);
    }

    [Fact]
    public void CreateErrorResponse_KnownReasonAndEnUsLocale_AttachesEnglishMessage() {
        var exception = BuildException(SchemataResources.NOT_FOUND);

        var details = GetDetails(exception.CreateErrorResponse(locale: "en-US"));

        var localized = Assert.Single(details.OfType<LocalizedMessageDetail>());
        Assert.Equal("en-US", localized.Locale);
        Assert.Equal("The requested resource was not found.", localized.Message);
    }

    [Fact]
    public void CreateErrorResponse_TemplatedReasonWithMetadata_FormatsMessage() {
        var exception = new SchemataException(400, ErrorCodes.InvalidArgument) {
            Details = [
                new ErrorInfoDetail {
                    Reason = SchemataResources.NOT_EMPTY,
                    Metadata = new() {
                        ["field"] = "Title",
                    },
                },
            ],
        };

        var details = GetDetails(exception.CreateErrorResponse(locale: "en-US"));

        var localized = Assert.Single(details.OfType<LocalizedMessageDetail>());
        Assert.Equal("'Title' must not be empty.", localized.Message);
    }

    [Fact]
    public void CreateErrorResponse_NamedPlaceholders_ResolveByMetadataKey() {
        var exception = new SchemataException(400, ErrorCodes.InvalidArgument) {
            Details = [
                new ErrorInfoDetail {
                    Reason   = SchemataResources.INVALID_PARENT,
                    Metadata = new() {
                        ["extra"]  = "ignored",
                        ["parent"] = "publishers/1",
                    },
                },
            ],
        };

        var details = GetDetails(exception.CreateErrorResponse(locale: "en-US"));

        var localized = Assert.Single(details.OfType<LocalizedMessageDetail>());
        Assert.Equal("The parent 'publishers/1' is invalid.", localized.Message);
    }

    [Fact]
    public void CreateErrorResponse_NamedPlaceholders_MissingKeyLeavesPlaceholderLiteral() {
        var exception = new SchemataException(400, ErrorCodes.InvalidArgument) {
            Details = [
                new ErrorInfoDetail {
                    Reason   = SchemataResources.INVALID_PARENT,
                    Metadata = new() {
                        ["other"] = "value",
                    },
                },
            ],
        };

        var details = GetDetails(exception.CreateErrorResponse(locale: "en-US"));

        var localized = Assert.Single(details.OfType<LocalizedMessageDetail>());
        Assert.Equal("The parent '{parent}' is invalid.", localized.Message);
    }

    [Fact]
    public void CreateErrorResponse_PositionalTemplate_UsesMetadataInsertionOrder() {
        var exception = new SchemataException(400, ErrorCodes.InvalidArgument) {
            Details = [
                new ErrorInfoDetail {
                    Reason   = SchemataResources.CONVERSION_FAILED,
                    Metadata = new() {
                        ["value"] = "abc",
                        ["type"]  = "Int32",
                    },
                },
            ],
        };

        var details = GetDetails(exception.CreateErrorResponse(locale: "en-US"));

        var localized = Assert.Single(details.OfType<LocalizedMessageDetail>());
        Assert.Equal("Unable to convert 'abc' to Int32.", localized.Message);
    }

    [Fact]
    public void CreateErrorResponse_MissingErrorInfo_LocalizesAutoInsertedInternal() {
        var exception = new SchemataException(500, ErrorCodes.Internal) { Details = [] };

        var details = GetDetails(exception.CreateErrorResponse(locale: "en-US"));

        var info = Assert.Single(details.OfType<ErrorInfoDetail>());
        Assert.Equal(ErrorCodes.Internal, info.Reason);

        var localized = Assert.Single(details.OfType<LocalizedMessageDetail>());
        Assert.Equal("en-US", localized.Locale);
        Assert.Equal("An internal server error occurred.", localized.Message);
    }

    [Theory]
    [InlineData(null, "schemata")]
    [InlineData("consumer.example.com", "consumer.example.com")]
    public void Create_Error_Response_Defaults_Only_A_Missing_Error_Detail_Domain(string? domain, string expected) {
        var exception = new SchemataException(400, ErrorCodes.FailedPrecondition) {
            Details = [new ErrorInfoDetail { Reason = "MIGRATION_REQUIRED", Domain = domain }],
        };

        var detail = Assert.Single(GetDetails(exception.CreateErrorResponse()).OfType<ErrorInfoDetail>());

        Assert.Equal(expected, detail.Domain);
        Assert.Equal("MIGRATION_REQUIRED", detail.Reason);
    }

    private static SchemataException BuildException(string reason) {
        return new(404, ErrorCodes.NotFound) {
            Details = [new ErrorInfoDetail { Reason = reason }],
        };
    }

    private static List<IErrorDetail> GetDetails(object? response) {
        var body = Assert.IsType<ErrorResponse>(response);
        Assert.NotNull(body.Error);
        Assert.NotNull(body.Error!.Details);
        return body.Error.Details!;
    }
}
