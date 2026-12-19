using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Xunit;

namespace Schemata.Abstractions.Tests;

public class LocalizedErrorResponseShould
{
    [Fact]
    public void CreateErrorResponse_ForLocaleWithTemplate_AttachesLocalizedMessage() {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        try {
            var exception = new NotFoundException();

            var result = exception.CreateErrorResponse(locale: "zh-CN");
            Assert.NotNull(result);
            var response = Assert.IsType<ErrorResponse>(result);

            var error   = response.Error;
            Assert.NotNull(error);
            var details = error.Details;
            Assert.NotNull(details);
            var localized = Assert.Single(details.OfType<LocalizedMessageDetail>());
            Assert.Equal("zh-CN", localized.Locale);
            Assert.NotEqual(exception.Message, localized.Message);
        } finally {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public void CreateErrorResponse_ForAbsentLocale_LeavesMessageUnlocalized() {
        var exception = new NotFoundException();

        var result = exception.CreateErrorResponse();
        Assert.NotNull(result);
        var response = Assert.IsType<ErrorResponse>(result);

        var error   = response.Error;
        Assert.NotNull(error);
        var details = error.Details;
        Assert.NotNull(details);
        Assert.Empty(details.OfType<LocalizedMessageDetail>());
    }

    [Fact]
    public void CreateErrorResponse_ForFieldViolationWithoutPlaceholders_FillsLocalizedMessage() {
        var exception = new ValidationException([
            new() {
                Field       = "page_token",
                Reason      = SchemataResources.INVALID_PAGE_TOKEN,
                Description = "The page token is invalid or has expired.",
            },
        ]);

        var result = exception.CreateErrorResponse(locale: "zh-CN");
        Assert.NotNull(result);
        var response = Assert.IsType<ErrorResponse>(result);

        var error   = response.Error;
        Assert.NotNull(error);
        var details = error.Details;
        Assert.NotNull(details);
        var badRequest = Assert.Single(details.OfType<BadRequestDetail>());
        Assert.NotNull(badRequest.FieldViolations);
        var violation = Assert.Single(badRequest.FieldViolations);
        Assert.NotNull(violation.LocalizedMessage);
        Assert.Equal("zh-CN", violation.LocalizedMessage.Locale);
        Assert.NotEqual(violation.Description, violation.LocalizedMessage.Message);
    }

    [Fact]
    public void Reused_Exception_Renders_Field_Messages_Independently() {
        var violation = new ErrorFieldViolation {
            Field = "page_token", Reason = SchemataResources.INVALID_PAGE_TOKEN,
            Description = "The page token is invalid or has expired.",
        };
        var supplied = new ErrorFieldViolation {
            Field = "filter", LocalizedMessage = new() { Locale = "de-DE", Message = "Eigener Text" },
        };
        var exception = new ValidationException([violation, supplied]);
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        try {
            var english = Render("en-US");
            var chinese = Render("zh-CN");
            var unlocalized = Render(null);

            Assert.Equal("en-US", english[0].LocalizedMessage?.Locale);
            Assert.Equal("zh-CN", chinese[0].LocalizedMessage?.Locale);
            Assert.NotEqual(english[0].LocalizedMessage?.Message, chinese[0].LocalizedMessage?.Message);
            Assert.Null(unlocalized[0].LocalizedMessage);
            Assert.Null(violation.LocalizedMessage);
            Assert.All(new[] { english, chinese, unlocalized }, fields => {
                Assert.Equal(SchemataResources.INVALID_PAGE_TOKEN, fields[0].Reason);
                Assert.Equal("Eigener Text", fields[1].LocalizedMessage?.Message);
                Assert.Equal("de-DE", fields[1].LocalizedMessage?.Locale);
            });
        } finally {
            CultureInfo.CurrentUICulture = previous;
        }

        List<ErrorFieldViolation> Render(string? locale) {
            var response = Assert.IsType<ErrorResponse>(exception.CreateErrorResponse(locale: locale));
            var detail = Assert.Single(response.Error!.Details!.OfType<BadRequestDetail>());
            return Assert.IsType<List<ErrorFieldViolation>>(detail.FieldViolations);
        }
    }

    [Fact]
    public void CreateErrorResponse_ForFieldViolationWithPlaceholders_LeavesLocalizedMessageEmpty() {
        var exception = new ValidationException([
            new() {
                Field       = "name",
                Reason      = SchemataResources.NOT_EMPTY,
                Description = "'Name' must not be empty.",
            },
        ]);

        var result = exception.CreateErrorResponse(locale: "zh-CN");
        Assert.NotNull(result);
        var response = Assert.IsType<ErrorResponse>(result);

        var error   = response.Error;
        Assert.NotNull(error);
        var details = error.Details;
        Assert.NotNull(details);
        var badRequest = Assert.Single(details.OfType<BadRequestDetail>());
        Assert.NotNull(badRequest.FieldViolations);
        var violation = Assert.Single(badRequest.FieldViolations);
        Assert.Null(violation.LocalizedMessage);
    }

    [Fact]
    public void CreateErrorResponse_ForValidationTemplateWithNamedFacts_Renders_The_Facts_Into_The_Locale() {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        try {
            var exception = new ValidationException(
                [
                    new() {
                        Field       = "parent",
                        Reason      = SchemataResources.INVALID_PARENT,
                        Description = "The parent 'tenants/acme' is invalid.",
                    },
                ],
                SchemataResources.INVALID_PARENT,
                new Dictionary<string, string?> { ["parent"] = "tenants/acme" });

            var result = exception.CreateErrorResponse(locale: "zh-CN");
            Assert.NotNull(result);
            var response = Assert.IsType<ErrorResponse>(result);

            var error   = response.Error;
            Assert.NotNull(error);
            var details = error.Details;
            Assert.NotNull(details);
            var localized = Assert.Single(details.OfType<LocalizedMessageDetail>());
            Assert.Equal("zh-CN", localized.Locale);
            Assert.Contains("tenants/acme", localized.Message, StringComparison.Ordinal);
        } finally {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
