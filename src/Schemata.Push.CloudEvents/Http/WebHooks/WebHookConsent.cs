using System;
using System.Collections.Frozen;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Schemata.Push.CloudEvents.Http;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.CloudEvents.Http.WebHooks;

/// <summary>Outcome of HTTP Web Hooks OPTIONS consent negotiation.</summary>
public enum WebHookConsentOutcome
{
    /// <summary>The destination granted permission for delivery.</summary>
    Granted,
    /// <summary>The destination deferred consent to a protected callback.</summary>
    Pending,
    /// <summary>Consent was denied, canceled, expired or superseded.</summary>
    Denied,
    /// <summary>Local HTTP capacity was unavailable before the verification request.</summary>
    Deferred,
}

/// <summary>Permitted requests per minute; a null rate explicitly authorizes <c>*</c>.</summary>
public sealed record WebHookAllowedRate(int? RequestsPerMinute);

/// <summary>Host settings for optional asynchronous Web Hooks consent.</summary>
public sealed class WebHookConsentOptions
{
    /// <summary>HTTPS directory under which the application accepts callback tickets.</summary>
    public Uri? CallbackBaseUri { get; set; }

    /// <summary>Finite rate when the callback does not supply a rate.</summary>
    public int CallbackDefaultRate { get; set; } = 10;

    /// <summary>Time for a matching OPTIONS response or callback to complete consent.</summary>
    public TimeSpan ChallengeLifetime { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>Negotiates HTTP Web Hooks consent for the selected managed subscription.</summary>
public sealed class WebHookConsent(IHttpClientFactory http, TimeProvider clock, IServiceProvider services, IOptions<WebHookConsentOptions> options)
{
    internal const string OriginHeader = "WebHook-Request-Origin";
    private const string CallbackContract = "cloudevents.webhooks.callback";
    private const int MaxTicketLength = 4096;

    private sealed record Ticket(PushEndpoint Endpoint, string Owner, string Origin, Guid Challenge);

    /// <summary>Negotiates registration-time consent for an exact subscription in the current authorized scope.</summary>
    public async ValueTask<WebHookConsentOutcome> VerifyAsync(PushEndpoint endpoint, CancellationToken ct = default) {
        if (endpoint.Provider != CloudEventsConstants.Provider) return WebHookConsentOutcome.Denied;
        var targets = services.GetRequiredService<ISubscriptionTargets>();
        var row = await targets.FindAsync(endpoint, ct);
        if (row is null || ReadTarget(row) is not { } target) return WebHookConsentOutcome.Denied;
        try {
            return await VerifyAsync(endpoint, target, null, ct);
        } catch (PushHttpAdmissionException) {
            return WebHookConsentOutcome.Denied;
        } catch (PushDestinationDeniedException error) {
            return error.Reason == PushHttpHandler.CapacityUnavailable ? WebHookConsentOutcome.Deferred : WebHookConsentOutcome.Denied;
        }
    }

    internal async ValueTask<WebHookConsentOutcome> VerifyAsync(PushEndpoint endpoint, CloudEventsWebHookDestination target,
                                                                PushDelivery? delivery, CancellationToken ct) {
        var states = services.GetRequiredService<PushBindingStateStore>();
        var protection = services.GetRequiredService<PushBindingProtection>();
        var subscriptions = services.GetRequiredService<ISubscriptionTargets>();
        var configuration = options.Value;
        var challengeId = Guid.NewGuid();
        string? material = null;
        var claimed = false;
        var outcome = WebHookConsentOutcome.Denied;
        using var request = new HttpRequestMessage(HttpMethod.Options, target.Address);
        request.Headers.TryAddWithoutValidation(OriginHeader, target.Origin);
        if (target.RequestedRate is { } requested) {
            request.Headers.TryAddWithoutValidation("WebHook-Request-Rate", requested.ToString(CultureInfo.InvariantCulture));
        }
        request.Options.Set(PushHttpHandler.BeforeSend, async (_, _, token) => {
            for (var retry = 0; retry < PushBindingStateStore.MaxConflictAttempts; retry++) {
                SchemataPushSubscription? current;
                if (target.BeforeSend is { } admit) {
                    var (row, denial) = await admit(token);
                    if (denial is not null) return denial;
                    current = row;
                } else current = await subscriptions.FindAsync(endpoint, token);
                if (current is not { Owner: { } owner, ProtectedBinding: { } binding } || !Matches(current, target)) {
                    return new PushNotSent(TransportStatus.Revoked, CloudEventsConstants.EndpointUnavailable);
                }
                var now = clock.GetUtcNow();
                if (delivery?.RemainingAt(now) <= TimeSpan.Zero) return new PushNotSent(TransportStatus.Expired, CloudEventsConstants.Expired);
                var state = states.Read(current);
                if (state.Permission == PushBindingPermission.Granted && delivery is not null) {
                    outcome = WebHookConsentOutcome.Granted;
                    return new PushNotSent(TransportStatus.Skipped, "webhooks.consent_already_granted");
                }
                if (state.Challenge is { } pending && pending.ExpiresAt > now) {
                    outcome = WebHookConsentOutcome.Pending;
                    return new PushNotSent(TransportStatus.Skipped, "webhooks.consent_pending");
                }
                var challenge = new PushBindingChallenge(challengeId, now + configuration.ChallengeLifetime);
                string? callback = null;
                if (configuration.CallbackBaseUri is { } baseUri) {
                    var ticket = protection.ProtectRequest(CallbackContract, new Ticket(endpoint, owner, target.Origin, challengeId), "ticket");
                    callback = new Uri(baseUri, Uri.EscapeDataString(ticket)).AbsoluteUri;
                }
                if (!await states.WriteAsync(current, state with { Challenge = challenge }, token)) continue;
                material = binding;
                claimed = true;
                if (callback is not null) request.Headers.TryAddWithoutValidation("WebHook-Request-Callback", callback);
                return null;
            }
            return new PushNotSent(TransportStatus.Rejected, "webhooks.admission_failed");
        });
        if (delivery?.ExpiresAt is { } expiresAt) {
            request.Options.Set(PushHttpHandler.Deadline, new PushHttpDeadline(expiresAt, clock));
        }

        try {
            HttpResponseMessage response;
            try {
                using var client = http.CreateClient(PushConstants.HttpClientName);
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            } catch (PushResponseBodyException evidence) {
                response = evidence.CreateHeaderResponse();
            } catch (PushHttpAdmissionException error) when (error.Result.Reason is "webhooks.consent_already_granted" or "webhooks.consent_pending") {
                return outcome;
            } catch (HttpRequestException) {
                return await CompleteAsync(granted: null, callback: false, ct);
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                return await CompleteAsync(granted: null, callback: false, ct);
            }
            using (response) {
                ct.ThrowIfCancellationRequested();
                var permit = ReadPermission(response, target.Origin);
                var callback = configuration.CallbackBaseUri is not null && response.IsSuccessStatusCode
                    && !response.Headers.Contains("WebHook-Allowed-Origin") && !response.Headers.Contains("WebHook-Allowed-Rate");
                return await CompleteAsync(permit, callback, ct);
            }
        } catch (Exception error) when (ct.IsCancellationRequested || error is PushDestinationDeniedException or PushHttpAdmissionException) {
            if (claimed) {
                using var settlement = new CancellationTokenSource(PushBindingStateStore.SettlementTimeout);
                try {
                    await CompleteAsync(granted: null, callback: false, settlement.Token);
                } catch (Exception failure) {
                    services.GetService<ILogger<WebHookConsent>>()?.LogWarning(
                        "Web Hooks challenge for {Reference} could not be cleared ({ErrorType}).", endpoint.Reference, failure.GetType().Name);
                }
            }
            throw;
        }

        bool Matches(SchemataPushSubscription current, CloudEventsWebHookDestination selected) => ReadTarget(current) is { } actual
            && actual.Origin == selected.Origin && StringComparer.Ordinal.Equals(actual.Address.OriginalString, selected.Address.OriginalString);

        async ValueTask<WebHookConsentOutcome> CompleteAsync(WebHookAllowedRate? granted, bool callback, CancellationToken token) {
            if (!claimed) return WebHookConsentOutcome.Denied;
            for (var retry = 0; retry < PushBindingStateStore.MaxConflictAttempts; retry++) {
                var current = await subscriptions.FindAsync(endpoint, token);
                if (current is null || !StringComparer.Ordinal.Equals(current.ProtectedBinding, material)) return WebHookConsentOutcome.Denied;
                var state = states.Read(current);
                if (state.Challenge is not { } pending || pending.Id != challengeId) return WebHookConsentOutcome.Denied;
                var now = clock.GetUtcNow();
                var valid = pending.ExpiresAt > now && !(delivery?.RemainingAt(now) <= TimeSpan.Zero)
                    && ISubscriptionTargets.IsInAudience(current, delivery?.Audience);
                var permission = state with { Permission = PushBindingPermission.Pending, Challenge = null };
                var result = WebHookConsentOutcome.Denied;
                if (valid && (granted is not null || callback && pending.CallbackReceived)) {
                    permission = Grant(state, pending.Id, granted is null ? pending.CallbackRate : granted.RequestsPerMinute, target.RequestedRate);
                    result = WebHookConsentOutcome.Granted;
                } else if (valid && callback) {
                    permission = permission with { Challenge = pending with { AwaitingCallback = true } };
                    result = WebHookConsentOutcome.Pending;
                }
                if (await states.WriteAsync(current, permission, token)) return result;
            }
            return WebHookConsentOutcome.Denied;
        }
    }

    /// <summary>Consumes one protected ticket after the application receives a verification callback.</summary>
    public async ValueTask<bool> AcceptCallbackAsync(string challenge, WebHookAllowedRate? allowedRate, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(challenge) || challenge.Length > MaxTicketLength || allowedRate is { RequestsPerMinute: <= 0 }) return false;
        Ticket? ticket;
        try {
            ticket = services.GetRequiredService<PushBindingProtection>().ReadRequest<Ticket>(CallbackContract, challenge, "ticket");
        } catch (Exception error) when (error is CryptographicException or FormatException or JsonException) {
            return false;
        }
        if (ticket is null) return false;

        var states = services.GetRequiredService<PushBindingStateStore>();
        var subscriptions = services.GetRequiredService<ISubscriptionTargets>();
        return await states.ForOwnerAsync(ticket.Owner, async () => {
            for (var retry = 0; retry < PushBindingStateStore.MaxConflictAttempts; retry++) {
                var row = await subscriptions.FindAsync(ticket.Endpoint, ct);
                if (row is null || row.Owner != ticket.Owner || ReadTarget(row) is not { } target || target.Origin != ticket.Origin) return false;
                var state = states.Read(row);
                if (state.Challenge is not { } pending || pending.Id != ticket.Challenge
                 || pending.CallbackReceived || pending.ExpiresAt <= clock.GetUtcNow()) return false;
                var rate = allowedRate is null ? options.Value.CallbackDefaultRate : allowedRate.RequestsPerMinute;
                var updated = pending.AwaitingCallback ? Grant(state, pending.Id, rate, target.RequestedRate)
                    : state with { Challenge = pending with { CallbackReceived = true, CallbackRate = rate } };
                if (await states.WriteAsync(row, updated, ct)) return true;
            }
            return false;
        });
    }

    internal CloudEventsWebHookDestination? ReadTarget(SchemataPushSubscription row) {
        var material = services.GetRequiredService<PushBindingProtection>().ReadBinding(row);
        if (material is null || row.Metadata is not { } metadata
         || !metadata.TryGetValue(CloudEventsConstants.RegistrationBinding, out var protocol)
         || protocol != CloudEventsConstants.Bindings.HttpWebHooks) return null;
        return CloudEventsWebHookDestination.FromBinding(material, metadata, FrozenSet<string>.Empty);
    }

    private static PushBindingState Grant(PushBindingState state, Guid revision, int? rate, int? requested) => state with {
        Permission = PushBindingPermission.Granted,
        Revision = revision,
        Challenge = null,
        AllowedRate = requested is { } bound ? rate is { } limit ? Math.Min(limit, bound) : bound : rate,
    };

    internal static WebHookAllowedRate? ReadPermission(HttpResponseMessage response, string requestedOrigin) {
        if (!response.IsSuccessStatusCode) {
            return null;
        }

        var origin = SingleField(response, "WebHook-Allowed-Origin");
        if (origin != "*" && !string.Equals(origin, requestedOrigin, StringComparison.Ordinal)) {
            return null;
        }

        var rate = SingleField(response, "WebHook-Allowed-Rate");
        if (rate == "*") {
            return new WebHookAllowedRate(null);
        }

        return int.TryParse(rate, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
            ? new WebHookAllowedRate(n)
            : null;
    }

    internal static string? SingleField(HttpResponseMessage response, string name) {
        if (!response.Headers.TryGetValues(name, out var values)) {
            return null;
        }

        string? single = null;
        foreach (var value in values) {
            if (single is not null) {
                return null;
            }

            single = value;
        }

        if (string.IsNullOrWhiteSpace(single)) {
            return null;
        }

        var trimmed = single.Trim();
        if (trimmed.Contains(',', StringComparison.Ordinal)) {
            return null;
        }

        for (var i = 0; i < trimmed.Length; i++) {
            if (char.IsWhiteSpace(trimmed[i]) || char.IsControl(trimmed[i])) {
                return null;
            }
        }

        return trimmed;
    }

    internal static bool IsValidDnsOrigin(string? origin) {
        if (string.IsNullOrEmpty(origin) || origin.Length > 259
         || origin.IndexOfAny(['/', '?', '#', '@', '[', ']', '\\']) >= 0) {
            return false;
        }

        var colon = origin.IndexOf(':');
        if (colon >= 0) {
            var portPart = origin[(colon + 1)..];
            if (portPart.Length == 0
             || !int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
             || port is <= 0 or > 65535) {
                return false;
            }
            origin = origin[..colon];
        }

        return origin.Length <= 253 && Uri.CheckHostName(origin) == UriHostNameType.Dns;
    }

}
