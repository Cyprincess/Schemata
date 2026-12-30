using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using Schemata.Push.Skeleton;

namespace Schemata.Push.CloudEvents.Http;

/// <summary>Classifies plain HTTP responses solely from observable HTTP protocol evidence.</summary>
public static class HttpCloudEventResponse
{
    private static readonly string[] Rfc9110DateFormats = [
        "ddd, dd MMM yyyy HH:mm:ss 'GMT'", // IMF-fixdate
        "dddd, dd-MMM-yy HH:mm:ss 'GMT'",  // obsolete RFC 850
        "ddd MMM  d HH:mm:ss yyyy",        // ANSI C asctime (single-digit day with two spaces)
        "ddd MMM dd HH:mm:ss yyyy",        // ANSI C asctime (two-digit day)
    ];

    /// <summary>Classifies <paramref name="response" /> using <see cref="TimeProvider.System" /> for relative <c>Retry-After</c> offsets.</summary>
    public static TransportResult Classify(HttpResponseMessage response) {
        return Classify(response, TimeProvider.System.GetUtcNow());
    }

    /// <summary>Classifies <paramref name="response" /> relative to <paramref name="now" /> without exposing destinations or bodies.</summary>
    public static TransportResult Classify(HttpResponseMessage response, DateTimeOffset now) {
        ArgumentNullException.ThrowIfNull(response);

        var statusCode = response.StatusCode;
        var code = (int)statusCode;
        if (code is >= 200 and <= 299) {
            return new TransportResult(TransportStatus.Accepted, Reason: $"http.{code}");
        }

        if (code is >= 300 and <= 399) {
            return new TransportResult(TransportStatus.Rejected, Reason: $"http.{code}");
        }

        if (statusCode == HttpStatusCode.RequestTimeout) {
            return new TransportResult(TransportStatus.Unknown, Reason: "http.408");
        }

        if (statusCode is HttpStatusCode.TooManyRequests or (HttpStatusCode)425 or HttpStatusCode.ServiceUnavailable) {
            return ClassifyTemporaryFailure(response, now, "http");
        }

        if (code is >= 400 and <= 499) {
            return new TransportResult(TransportStatus.Rejected, Reason: $"http.{code}");
        }

        return new TransportResult(TransportStatus.Unknown, Reason: $"http.{code}");
    }

    internal static TransportResult ClassifyTemporaryFailure(HttpResponseMessage response, DateTimeOffset now, string protocol) {
        var reason = $"{protocol}.{(int)response.StatusCode}";
        var retryAt = TryParseRetryAfter(response, now);
        if (retryAt is null && response.Headers.NonValidated.Contains("Retry-After")) {
            return new TransportResult(TransportStatus.Rejected, Reason: $"{reason}.invalid_retry_after");
        }

        return new TransportResult(TransportStatus.TransientFailure, Reason: reason, RetryAt: retryAt);
    }

    internal static DateTimeOffset? TryParseRetryAfter(HttpResponseMessage response, DateTimeOffset now) {
        if (!response.Headers.NonValidated.TryGetValues("Retry-After", out var values) || values.Count != 1) {
            return null;
        }
        using var enumerator = values.GetEnumerator();
        return enumerator.MoveNext() ? TryParseRetryAfterValue(enumerator.Current, now) : null;
    }

    private static DateTimeOffset? TryParseRetryAfterValue(string? raw, DateTimeOffset now) {
        if (string.IsNullOrWhiteSpace(raw)) {
            return null;
        }

        var trimmed = raw.Trim();

        // Reject comma-joined multiple values while keeping the single comma inside IMF-fixdate / RFC 850 HTTP-date.
        var allDigits = true;
        for (var i = 0; i < trimmed.Length; i++) {
            if (trimmed[i] is < '0' or > '9') {
                allDigits = false;
                break;
            }
        }

        if (allDigits) {
            var maxSeconds = (DateTime.MaxValue.Ticks - Math.Max(now.Ticks, now.UtcTicks)) / TimeSpan.TicksPerSecond;
            return long.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds <= maxSeconds
                ? now.AddTicks(seconds * TimeSpan.TicksPerSecond)
                : null;
        }

        if (DateTimeOffset.TryParseExact(
                trimmed,
                Rfc9110DateFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed)) {
            return parsed;
        }

        return null;
    }
}
