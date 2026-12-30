using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.CloudEvents.Http.WebHooks;

/// <summary>Consent lifecycle mode for CloudEvents HTTP Web Hooks delivery.</summary>
public enum WebHookConsentMode
{
    /// <summary>Consent and allowed rate were pre-authorized out-of-band by the application without sending OPTIONS.</summary>
    ApplicationApproved,

    /// <summary>Consent must already have been negotiated via <see cref="WebHookConsent.VerifyAsync(PushEndpoint, CancellationToken)" />.</summary>
    VerifyOnRegistration,

    /// <summary>Negotiate OPTIONS consent on first send when consent is not yet granted.</summary>
    VerifyOnFirstSend,
}

/// <summary>Application-configured CloudEvents HTTP Web Hooks delivery destination.</summary>
/// <param name="Address">Authorized HTTPS address.</param>
/// <param name="Mode">HTTP event encoding mode.</param>
/// <param name="AllowedExtensions">Permitted extension names.</param>
/// <param name="Origin">DNS name expression identifying the sending system for <c>WebHook-Request-Origin</c>.</param>
/// <param name="Consent">Consent lifecycle mode governing OPTIONS abuse protection.</param>
/// <param name="RequestedRate">Optional positive integer requests-per-minute value sent in <c>WebHook-Request-Rate</c>.</param>
public sealed record CloudEventsWebHookDestination(
    Uri Address, CloudEventMode Mode, IReadOnlySet<string> AllowedExtensions, string Origin, WebHookConsentMode Consent, int? RequestedRate
) : CloudEventsHttpDestination(Address, Mode, AllowedExtensions)
{
    public override string Binding => CloudEventsConstants.Bindings.HttpWebHooks;

    internal const string OriginKey = "cloudevents.origin";
    internal const string ConsentKey = "cloudevents.consent";
    internal const string RateKey = "cloudevents.requested_rate";
    internal const string AccessTokenKey = "access_token";
    internal const string AuthorizationKey = "authorization";

    internal WebHookToken? Token { get; init; }

    internal static CloudEventsWebHookDestination FromBinding(
        PushBindingMaterial material, IReadOnlyDictionary<string, string?> metadata, IReadOnlySet<string> extensions
    ) {
        if (!Uri.TryCreate(material.Address, UriKind.Absolute, out var address) || !IsValidAddress(address)
         || !metadata.TryGetValue(OriginKey, out var origin) || origin is null || !WebHookConsent.IsValidDnsOrigin(origin)) {
            throw new CloudEventFormatException("webhooks.invalid_destination");
        }

        var consent = metadata.TryGetValue(ConsentKey, out var mode) ? mode switch {
            "approved" => WebHookConsentMode.ApplicationApproved,
            "registration" => WebHookConsentMode.VerifyOnRegistration,
            "first-send" => WebHookConsentMode.VerifyOnFirstSend,
            _ => throw new CloudEventFormatException("webhooks.invalid_destination"),
        } : WebHookConsentMode.VerifyOnFirstSend;

        int? rate = null;
        if (metadata.TryGetValue(RateKey, out var rawRate)) {
            if (!int.TryParse(rawRate, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
             || value <= 0) {
                throw new CloudEventFormatException("webhooks.invalid_requested_rate");
            }
            rate = value;
        }

        var target = new CloudEventsWebHookDestination(address, ReadMode(metadata), extensions, origin, consent, rate) {
            Token = ReadToken(material.Credentials),
        };
        return target.HasQueryToken() ? throw new CloudEventFormatException("webhooks.invalid_credentials") : target;
    }

    private static WebHookToken? ReadToken(Dictionary<string, string?>? credentials) {
        if (credentials is null || credentials.Count == 0) return null;
        if (credentials.Count == 1) {
            if (credentials.TryGetValue(AccessTokenKey, out var token) && !string.IsNullOrWhiteSpace(token)) {
                return new WebHookToken.Query(token);
            }
            if (credentials.TryGetValue(AuthorizationKey, out var header) && header is not null
             && header.IndexOf(' ') is var separator && separator > 0 && separator < header.Length - 1) {
                return new WebHookToken.Header(header[..separator], header[(separator + 1)..]);
            }
        }
        throw new CloudEventFormatException("webhooks.invalid_credentials");
    }

    internal bool HasQueryToken() {
        var query = Address.Query;
        if (query.Length == 0) return false;

        foreach (var pair in query[1..].Split('&')) {
            var separator = pair.IndexOf('=');
            var key = separator < 0 ? pair : pair[..separator];
            if (string.Equals(Uri.UnescapeDataString(key), AccessTokenKey, StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }
        return false;
    }
}

/// <summary>Authorization token for one Web Hooks POST.</summary>
public abstract record WebHookToken
{
    private WebHookToken() { }

    /// <summary>HTTP <c>Authorization</c> header credential (<c>Scheme Value</c>).</summary>
    public sealed record Header(string Scheme, string Value) : WebHookToken;

    /// <summary>POST-only appended <c>access_token</c> query credential (explicitly authorized when header auth is unavailable).</summary>
    public sealed record Query(string Value) : WebHookToken;
}

/// <summary>Optional external credential source for an authorized HTTP Web Hooks binding.</summary>
public interface IWebHookCredentials
{
    /// <summary>Returns the current authorization token for <paramref name="endpoint" />, or <see langword="null" /> if unavailable.</summary>
    ValueTask<WebHookToken?> GetAsync(PushEndpoint endpoint, CancellationToken ct = default);
}
