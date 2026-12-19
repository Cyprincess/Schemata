using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.WebPush;

/// <summary>
///     Web Push delivery provider. Delivery is one POST per subscription endpoint
///     following RFC 8030 section 5 (TTL always sent per section 5.2; Urgency per section 5.3;
///     <see cref="PushOptions.CollapseKey" /> maps to the Topic replacement header per section 5.4);
///     payloads are encrypted per RFC 8291; requests self-identify with VAPID per RFC 8292.
/// </summary>
/// <remarks>
///     The provider keeps no delivery ledger and no retry state: a rejected send is reported as
///     <see cref="TransportStatus.Failed" /> (or <see cref="TransportStatus.Expired" /> on 404/410)
///     and redelivery is an application concern expressed by scheduling another send through the
///     Push Scheduling bridge (<c>IScheduledPushService</c>).
///     Subscription rows are addressed with provider <see cref="WebPushConstants.Provider" />,
///     the endpoint URL as the provider key, and the Push API keys in
///     <see cref="WebPushConstants.PublicKeyMetadata" /> and
///     <see cref="WebPushConstants.AuthSecretMetadata" />.
/// </remarks>
public sealed class WebPushTransport(
    IPushSubscriptionManager subscriptions,
    IHttpClientFactory       clients,
    IOptions<WebPushOptions> options,
    TimeProvider?            time = null
) : IPushTransport
{
    private static readonly JsonWebTokenHandler Tokens = new();
    private static readonly CryptoProviderFactory SigningProviders = new() { CacheSignatureProviders = false };

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string Name => WebPushConstants.Provider;

    public async ValueTask<TransportResult> TrySendAsync(PushContext context, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        if (context.Target is not RecipientTarget recipient) {
            return TransportResult.Skipped(Name);
        }

        var configuration = options.Value;

        ECDsa? signing;
        try {
            signing = LoadSigningKey(configuration);
        } catch (Exception exception) when (exception is FormatException or CryptographicException) {
            return TransportResult.Failed(Name, $"invalid VAPID key configuration: {exception.Message}");
        }

        if (signing is null) {
            return TransportResult.Failed(
                Name,
                "Web Push delivery requires VAPID keys: set WebPushOptions.VapidPublicKey and WebPushOptions.VapidPrivateKey");
        }

        using (signing) {
            if (configuration.TokenLifetime <= TimeSpan.Zero || configuration.TokenLifetime > WebPushOptions.MaxTokenLifetime) {
                return TransportResult.Failed(
                    Name,
                    $"WebPushOptions.TokenLifetime must be positive and at most 24 hours (RFC 8292 section 2); got {configuration.TokenLifetime}");
            }

            var ttl = context.Options.TimeToLive ?? configuration.DefaultTimeToLive;
            if (ttl < TimeSpan.Zero) {
                return TransportResult.Failed(Name, $"a negative TTL is not a valid RFC 8030 section 5.2 value; got {ttl}");
            }

            if (!IsValidTopic(context.Options.CollapseKey)) {
                return TransportResult.Failed(
                    Name,
                    "PushOptions.CollapseKey maps to the RFC 8030 section 5.4 Topic header: at most 32 characters from the URL-safe Base64 alphabet");
            }

            var payload = context.GetPayloadBytes();
            var endpoints = ImmutableArray.CreateBuilder<PushEndpointResult>();
            try {
                await foreach (var subscription in subscriptions.GetForOwnerAsync(recipient.Subject, Name, ct)) {
                    ct.ThrowIfCancellationRequested();
                    var outcome = await SendToEndpointAsync(subscription, payload, context.Options, ttl, signing, configuration, ct);
                    endpoints.Add(outcome);
                }
                ct.ThrowIfCancellationRequested();
            } catch (OperationCanceledException error) when (ct.IsCancellationRequested && endpoints.Count != 0) {
                throw new PushDeliveryCanceledException([Summarize(endpoints.ToImmutable())], ct, error);
            }

            return Summarize(endpoints.ToImmutable());
        }
    }

    private TransportResult Summarize(ImmutableArray<PushEndpointResult> endpoints) {
        if (endpoints.IsEmpty) return TransportResult.Skipped(Name);
        if (endpoints.Length == 1) {
            var endpoint = endpoints[0];
            return new(Name, endpoint.Status, endpoint.Address, endpoint.Provider, endpoint.Error) { Endpoints = endpoints };
        }

        var accepted = 0;
        var expired = 0;
        string? lastError = null;
        foreach (var endpoint in endpoints) {
            if (endpoint.Status == TransportStatus.Sent) accepted++;
            if (endpoint.Status == TransportStatus.Expired) expired++;
            lastError = endpoint.Error ?? lastError;
        }

        var result = accepted == endpoints.Length ? TransportResult.Sent(Name)
            : expired == endpoints.Length ? TransportResult.Expired(Name, lastError ?? string.Empty)
            : TransportResult.Failed(Name, $"{accepted} accepted, {expired} expired, {endpoints.Length - accepted - expired} failed; last error: {lastError}");
        return result with { Endpoints = endpoints };
    }

    private async Task<PushEndpointResult> SendToEndpointAsync(SchemataPushSubscription subscription, byte[] payload,
        PushOptions delivery, TimeSpan ttl, ECDsa signing, WebPushOptions configuration, CancellationToken ct) {
        var id = subscription.CanonicalName;
        if (!Uri.TryCreate(subscription.ProviderKey, UriKind.Absolute, out var endpoint)) {
            return new(id, TransportStatus.Failed, null, null, "the subscription provider key is not an absolute push resource URL", null);
        }

        var address = endpoint.GetLeftPart(UriPartial.Authority);
        if (string.Equals(endpoint.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) {
            if (!configuration.AllowHttpEndpoints) {
                return new(id, TransportStatus.Failed, address, null, "Web Push endpoints require HTTPS unless WebPushOptions.AllowHttpEndpoints is enabled (RFC 8030 section 5)", null);
            }
        } else if (!string.Equals(endpoint.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) {
            return new(id, TransportStatus.Failed, address, null, $"the subscription provider key scheme '{endpoint.Scheme}' is not a supported push endpoint scheme", null);
        }

        try {
            var result = await DeliverAsync(endpoint, subscription, payload, delivery, ttl, signing, configuration, ct);
            return new(id, result.Status, address, result.Reference, result.Error, (int?)result.StatusCode);
        } catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested) {
            return new(id, TransportStatus.Failed, address, null, error.Message, null);
        }
    }

    private readonly record struct DeliveryOutcome(TransportStatus Status, string? Reference = null, string? Error = null,
        HttpStatusCode? StatusCode = null);

    private async Task<DeliveryOutcome> DeliverAsync(
        Uri                      endpoint,
        SchemataPushSubscription subscription,
        byte[]                   payload,
        PushOptions              delivery,
        TimeSpan                 ttl,
        ECDsa                    signing,
        WebPushOptions           configuration,
        CancellationToken        ct
    ) {
        if (subscription.Metadata is null
         || !subscription.Metadata.TryGetValue(WebPushConstants.PublicKeyMetadata, out var publicKey) || string.IsNullOrWhiteSpace(publicKey)
         || !subscription.Metadata.TryGetValue(WebPushConstants.AuthSecretMetadata, out var authSecret) || string.IsNullOrWhiteSpace(authSecret)) {
            return new(
                TransportStatus.Failed,
                Error: $"the subscription lacks the {WebPushConstants.PublicKeyMetadata}/{WebPushConstants.AuthSecretMetadata} keys the Push API supplies");
        }

        var content = WebPushEncryption.Encrypt(payload, Base64UrlEncoder.DecodeBytes(publicKey), Base64UrlEncoder.DecodeBytes(authSecret));

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.TryAddWithoutValidation("TTL", ((long)ttl.TotalSeconds).ToString(CultureInfo.InvariantCulture));
        request.Headers.TryAddWithoutValidation("Urgency", UrgencyOf(delivery.Priority));
        if (!string.IsNullOrEmpty(delivery.CollapseKey)) {
            request.Headers.TryAddWithoutValidation("Topic", delivery.CollapseKey);
        }

        request.Headers.TryAddWithoutValidation("Authorization", CreateAuthorization(endpoint, signing, configuration));

        request.Content = new ByteArrayContent(content);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentEncoding.Add("aes128gcm");

        using var response = await clients.CreateClient(WebPushConstants.HttpClientName).SendAsync(request, ct);
        if (response.IsSuccessStatusCode) {
            return new(TransportStatus.Sent, response.Headers.Location?.ToString(), StatusCode: response.StatusCode);
        }

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) {
            return new(
                TransportStatus.Expired,
                Error: "the push service reports the subscription is expired or gone (RFC 8030 section 7.3)",
                StatusCode: response.StatusCode);
        }

        var message = response.StatusCode switch {
            HttpStatusCode.RequestEntityTooLarge => "the push service rejected the payload as too large (RFC 8030 section 7.2)",
            (HttpStatusCode)429                  => "the push service throttled the request",
            HttpStatusCode.BadRequest            => "the push service rejected the request as malformed",
            var status                           => $"the push service returned {(int)status} ({response.ReasonPhrase})",
        };
        return new(TransportStatus.Failed, Error: message, StatusCode: response.StatusCode);
    }

    private string CreateAuthorization(Uri endpoint, ECDsa signing, WebPushOptions configuration) {
        var descriptor = new SecurityTokenDescriptor {
            Audience           = endpoint.GetLeftPart(UriPartial.Authority),
            Expires            = (_time.GetUtcNow() + configuration.TokenLifetime).UtcDateTime,
            SigningCredentials = new(new ECDsaSecurityKey(signing), SecurityAlgorithms.EcdsaSha256) {
                CryptoProviderFactory = SigningProviders,
            },
        };
        if (!string.IsNullOrWhiteSpace(configuration.Subject)) {
            descriptor.Claims = new Dictionary<string, object> { ["sub"] = configuration.Subject };
        }

        return $"vapid t={Tokens.CreateToken(descriptor)}, k={configuration.VapidPublicKey}";
    }

    private static ECDsa? LoadSigningKey(WebPushOptions configuration) {
        if (string.IsNullOrWhiteSpace(configuration.VapidPublicKey) || string.IsNullOrWhiteSpace(configuration.VapidPrivateKey)) {
            return null;
        }

        var publicKey = Base64UrlEncoder.DecodeBytes(configuration.VapidPublicKey);
        if (publicKey.Length != 65 || publicKey[0] != 0x04) {
            throw new FormatException("VapidPublicKey is a base64url-encoded 65-octet X9.62 uncompressed P-256 point");
        }

        return ECDsa.Create(new ECParameters {
            Curve = ECCurve.NamedCurves.nistP256,
            D     = Base64UrlEncoder.DecodeBytes(configuration.VapidPrivateKey),
            Q = new() {
                X = publicKey[1..33],
                Y = publicKey[33..],
            },
        });
    }

    private static string UrgencyOf(PushPriority priority) {
        return priority switch {
            PushPriority.Low               => "low",
            PushPriority.High              => "high",
            PushPriority.Urgent            => "high", // RFC 8030 section 5.3 tops out at "high"
            _                              => "normal",
        };
    }

    private static bool IsValidTopic(string? topic) {
        if (string.IsNullOrEmpty(topic)) {
            return true;
        }

        if (topic.Length > 32) {
            return false;
        }

        foreach (var c in topic) {
            var valid = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_';
            if (!valid) {
                return false;
            }
        }

        return true;
    }
}
