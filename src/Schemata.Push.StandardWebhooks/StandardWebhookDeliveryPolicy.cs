using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using Schemata.Push.Skeleton;

namespace Schemata.Push.StandardWebhooks;

/// <summary>HTTP response status and <c>Retry-After</c> classifier for Standard Webhooks outbound POSTs.</summary>
public static class StandardWebhookDeliveryPolicy
{
    /// <summary>Classifies an actual received HTTP response into a safe redacted <see cref="TransportResult" />.</summary>
    public static TransportResult Classify(HttpResponseMessage response, DateTimeOffset receivedAt) {
        ArgumentNullException.ThrowIfNull(response);

        var status = (int)response.StatusCode;
        return status switch {
            >= 200 and <= 299 => new(TransportStatus.Accepted),
            410               => new(TransportStatus.Revoked, "endpoint-gone"),
            429 or 502 or 504 => new(TransportStatus.TransientFailure, "endpoint-throttled", RetryAt: RetryAt(response, receivedAt)),
            408 or 500 or 503 => new(TransportStatus.TransientFailure, "remote-temporary-failure", RetryAt: RetryAt(response, receivedAt)),
            >= 300 and <= 399 => new(TransportStatus.Rejected, "redirect-denied"),
            _                 => new(TransportStatus.Rejected, "remote-rejected"),
        };
    }

    /// <summary>
    ///     Parses a single RFC 9110 §10.2.3 <c>Retry-After</c> header into an earliest retry time.
    ///     Duplicate, negative, or malformed headers are ignored; past dates and zero seconds return
    ///     <see langword="null" />; oversized nonnegative digit counts saturate at <see cref="DateTimeOffset.MaxValue" />.
    /// </summary>
    internal static DateTimeOffset? RetryAt(HttpResponseMessage response, DateTimeOffset receivedAt) {
        if (!response.Headers.NonValidated.TryGetValues("Retry-After", out var values) || values.Count != 1) {
            return null;
        }

        using var enumerator = values.GetEnumerator();
        if (!enumerator.MoveNext()) {
            return null;
        }

        var raw = enumerator.Current.Trim();
        if (raw.Length == 0) {
            return null;
        }

        if (IsAllAsciiDigits(raw)) {
            if (!ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)) {
                return DateTimeOffset.MaxValue;
            }

            if (seconds == 0) {
                return null;
            }

            var maxWholeSeconds = (ulong)(DateTimeOffset.MaxValue - receivedAt).TotalSeconds;
            if (seconds >= maxWholeSeconds) {
                return DateTimeOffset.MaxValue;
            }

            try {
                return receivedAt.AddSeconds(seconds);
            } catch (ArgumentOutOfRangeException) {
                return DateTimeOffset.MaxValue;
            }
        }

        if (RetryConditionHeaderValue.TryParse(raw, out var parsed) && parsed.Date is { } date) {
            return date <= receivedAt ? null : date;
        }

        return null;
    }

    private static bool IsAllAsciiDigits(string value) {
        for (var i = 0; i < value.Length; i++) {
            var c = value[i];
            if (c < '0' || c > '9') {
                return false;
            }
        }

        return value.Length > 0;
    }
}
