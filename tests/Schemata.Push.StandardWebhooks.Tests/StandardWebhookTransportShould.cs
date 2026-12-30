using System;
using System.Net;
using System.Net.Http;
using Schemata.Push.Skeleton;
using Xunit;

namespace Schemata.Push.StandardWebhooks.Tests;

public sealed class StandardWebhookDeliveryPolicyShould
{
    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData(200, TransportStatus.Accepted, null)]
    [InlineData(204, TransportStatus.Accepted, null)]
    [InlineData(299, TransportStatus.Accepted, null)]
    [InlineData(302, TransportStatus.Rejected, "redirect-denied")]
    [InlineData(307, TransportStatus.Rejected, "redirect-denied")]
    [InlineData(400, TransportStatus.Rejected, "remote-rejected")]
    [InlineData(401, TransportStatus.Rejected, "remote-rejected")]
    [InlineData(403, TransportStatus.Rejected, "remote-rejected")]
    [InlineData(404, TransportStatus.Rejected, "remote-rejected")]
    [InlineData(413, TransportStatus.Rejected, "remote-rejected")]
    [InlineData(408, TransportStatus.TransientFailure, "remote-temporary-failure")]
    [InlineData(429, TransportStatus.TransientFailure, "endpoint-throttled")]
    [InlineData(500, TransportStatus.TransientFailure, "remote-temporary-failure")]
    [InlineData(502, TransportStatus.TransientFailure, "endpoint-throttled")]
    [InlineData(503, TransportStatus.TransientFailure, "remote-temporary-failure")]
    [InlineData(504, TransportStatus.TransientFailure, "endpoint-throttled")]
    [InlineData(501, TransportStatus.Rejected, "remote-rejected")]
    [InlineData(505, TransportStatus.Rejected, "remote-rejected")]
    [InlineData(410, TransportStatus.Revoked, "endpoint-gone")]
    public void Classify_Per_Target_Http_Status_Codes_Accurately(int statusCode, TransportStatus expectedStatus, string? expectedReason) {
        using var response = new HttpResponseMessage((HttpStatusCode)statusCode) {
            ReasonPhrase = "secret-reason-phrase", Content = new StringContent("secret-response-body"),
        };
        if (statusCode is >= 300 and <= 399) response.Headers.Location = new Uri("https://other.example.test/redirect?token=abc");
        var result = StandardWebhookDeliveryPolicy.Classify(response, WebhookVectors.When);
        Assert.IsNotType<PushNotSent>(result);
        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(expectedReason, result.Reason);
        Assert.Null(result.Receipt);

    }

    [Fact]
    [Trait("Layer", "Unit")]
    public void Treat_Retry_After_As_A_Lower_Bound() {
        var now = WebhookVectors.When;

        // 120 seconds delta.
        using (var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)) {
            resp.Headers.TryAddWithoutValidation("Retry-After", "120");
            var classified = StandardWebhookDeliveryPolicy.Classify(resp, now);
            Assert.Equal(now.AddSeconds(120), classified.RetryAt);
        }

        // Valid HTTP-date (with comma inside the RFC 9110 date).
        var futureDate = now.AddMinutes(5);
        using (var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)) {
            resp.Headers.TryAddWithoutValidation("Retry-After", futureDate.ToString("R"));
            var classified = StandardWebhookDeliveryPolicy.Classify(resp, now);
            Assert.Equal(futureDate, classified.RetryAt);
        }

        // Duplicate headers -> ignored.
        using (var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)) {
            resp.Headers.TryAddWithoutValidation("Retry-After", "60");
            resp.Headers.TryAddWithoutValidation("Retry-After", "120");
            Assert.Null(StandardWebhookDeliveryPolicy.Classify(resp, now).RetryAt);
        }

        // Past date and zero seconds -> null (no wait added).
        using (var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)) {
            resp.Headers.TryAddWithoutValidation("Retry-After", now.AddSeconds(-10).ToString("R"));
            Assert.Null(StandardWebhookDeliveryPolicy.Classify(resp, now).RetryAt);
        }
        using (var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)) {
            resp.Headers.TryAddWithoutValidation("Retry-After", "0");
            Assert.Null(StandardWebhookDeliveryPolicy.Classify(resp, now).RetryAt);
        }

        // Negative or malformed -> null.
        using (var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)) {
            resp.Headers.TryAddWithoutValidation("Retry-After", "-30");
            Assert.Null(StandardWebhookDeliveryPolicy.Classify(resp, now).RetryAt);
        }

        // Oversized digits-only value saturates conservatively at DateTimeOffset.MaxValue.
        using (var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)) {
            resp.Headers.TryAddWithoutValidation("Retry-After", "99999999999999999999999999999");
            Assert.Equal(DateTimeOffset.MaxValue, StandardWebhookDeliveryPolicy.Classify(resp, now).RetryAt);
        }
    }
}

