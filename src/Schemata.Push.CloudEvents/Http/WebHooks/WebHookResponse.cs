using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;

namespace Schemata.Push.CloudEvents.Http.WebHooks;

/// <summary>Classifies observed Web Hooks responses and settles rate or retirement evidence on the admitted binding.</summary>
public sealed class WebHookResponse(IServiceProvider services)
{
    internal ValueTask<TransportResult> ClassifyAsync(HttpResponseMessage response, PushEndpoint endpoint, string? material,
        Guid revision, DateTimeOffset now, int? rate, PushResponseBodyFailure? bodyFailure) {
        var code = (int)response.StatusCode;
        if (code is >= 200 and <= 299) {
            return ValueTask.FromResult(bodyFailure == PushResponseBodyFailure.TooLarge
                ? new TransportResult(TransportStatus.Accepted, $"webhooks.{code}.response_too_large")
                : ClassifySuccess(response, code, bodyFailure));
        }
        if (response.StatusCode is HttpStatusCode.Gone or HttpStatusCode.TooManyRequests) {
            return SettleAsync(response, endpoint, material, revision, now, rate);
        }
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable) {
            return ValueTask.FromResult(HttpCloudEventResponse.ClassifyTemporaryFailure(response, now, "webhooks"));
        }
        return ValueTask.FromResult(new TransportResult(code is >= 300 and <= 499 && response.StatusCode != HttpStatusCode.RequestTimeout
            ? TransportStatus.Rejected : TransportStatus.Unknown, $"webhooks.{code}"));
    }

    private async ValueTask<TransportResult> SettleAsync(HttpResponseMessage response, PushEndpoint endpoint, string? material,
                                                         Guid revision, DateTimeOffset now, int? rate) {
        var gone = response.StatusCode == HttpStatusCode.Gone;
        using var settlement = new CancellationTokenSource(PushBindingStateStore.SettlementTimeout);
        try {
            var targets = services.GetRequiredService<ISubscriptionTargets>();
            var states = services.GetRequiredService<PushBindingStateStore>();
            DateTimeOffset? retryAt = null;
            if (!gone) {
                if (HttpCloudEventResponse.TryParseRetryAfter(response, now) is { } lowerBound) {
                    retryAt = MaxWithRateLowerBound(lowerBound, now, rate);
                } else if (rate is > 0) {
                    retryAt = MaxWithRateLowerBound(now, now, rate);
                }
            }
            for (var retry = 0; retry < PushBindingStateStore.MaxConflictAttempts; retry++) {
                var row = await targets.FindAsync(endpoint, settlement.Token);
                if (row is null || material is null || !StringComparer.Ordinal.Equals(row.ProtectedBinding, material)) {
                    return new TransportResult(TransportStatus.Revoked, gone ? "webhooks.410" : "webhooks.429.stale");
                }
                var before = states.Read(row);
                if (before.Revision != revision) {
                    return new TransportResult(TransportStatus.Revoked, gone ? "webhooks.410.stale" : "webhooks.429.stale");
                }
                if (gone) {
                    if (await targets.RetireAsync(endpoint, row.Timestamp, settlement.Token)) return new TransportResult(TransportStatus.Revoked, "webhooks.410");
                } else {
                    var merged = PushBindingStateStore.MergePause(before, retryAt);
                    if (merged == before || await states.WriteAsync(row, merged, settlement.Token)) {
                        return new TransportResult(TransportStatus.TransientFailure, "webhooks.429", RetryAt: merged.NotBefore);
                    }
                }
            }
        } catch (Exception error) {
            LogSettlementFailure(endpoint, (int)response.StatusCode, error);
        }
        return gone ? new TransportResult(TransportStatus.Revoked, "webhooks.410.retirement_failed")
            : new TransportResult(TransportStatus.TransientFailure, "webhooks.429.pause_failed");
    }

    private void LogSettlementFailure(PushEndpoint endpoint, int statusCode, Exception error) =>
        services.GetService<ILogger<WebHookResponse>>()?.LogWarning(
            "Web Hooks HTTP {StatusCode} settlement failed for {Endpoint} ({ErrorType}).", statusCode, endpoint.Reference, error.GetType().Name);

    private static DateTimeOffset MaxWithRateLowerBound(DateTimeOffset notBefore, DateTimeOffset now, int? permittedRequestsPerMinute) {
        if (permittedRequestsPerMinute is not { } rpm || rpm <= 0) {
            return notBefore;
        }
        var interval = (TimeSpan.TicksPerMinute + rpm - 1) / rpm;
        var room = DateTime.MaxValue.Ticks - Math.Max(now.Ticks, now.UtcTicks);
        var rateFloor = interval <= room ? now.AddTicks(interval) : DateTimeOffset.MaxValue;
        return rateFloor > notBefore ? rateFloor : notBefore;
    }

    private static TransportResult ClassifySuccess(
        HttpResponseMessage response, int code, PushResponseBodyFailure? bodyFailure
    ) {
        if (response.StatusCode == HttpStatusCode.Accepted) {
            return new TransportResult(TransportStatus.Accepted, "webhooks.202.processing_incomplete");
        }
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created)) {
            return new TransportResult(TransportStatus.Accepted, $"webhooks.{code}");
        }

        if (bodyFailure == PushResponseBodyFailure.Interrupted) {
            return new TransportResult(TransportStatus.Accepted, $"webhooks.{code}.response_unavailable");
        }

        var content = response.Content;
        var hasBody = content.Headers.ContentLength > 0;
        if (!hasBody && response.StatusCode == HttpStatusCode.OK) {
            return new TransportResult(TransportStatus.Accepted, "webhooks.200.empty_body");
        }
        if (hasBody && content.Headers.ContentType is null) {
            return new TransportResult(TransportStatus.Accepted, $"webhooks.{code}.missing_content_type");
        }
        return new TransportResult(TransportStatus.Accepted, $"webhooks.{code}");
    }
}
