using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Push.Foundation;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.WebPush;

/// <summary>
///     Single-target Web Push delivery provider implementing RFC 8030 delivery, RFC 8291
///     <c>aes128gcm</c> encryption, and RFC 8292 VAPID self-identification over the shared
///     egress-constrained <see cref="PushHttpHandler" />.
/// </summary>
public sealed class WebPushTransport(
    ISubscriptionTargets     subscriptions,
    IHttpClientFactory       http,
    IOptions<WebPushOptions> options,
    IDataProtectionProvider  protection,
    IServiceProvider         services,
    TimeProvider?            time = null,
    IWebPushCredentials?     credentials = null
) : IPushTransport
{
    private static readonly JsonWebTokenHandler   Tokens           = new();
    private static readonly CryptoProviderFactory SigningProviders = new() { CacheSignatureProviders = false };

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly PushBindingProtection _bindings = new(protection);

    public async ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(attempt);
        ct.ThrowIfCancellationRequested();

        var delivery = attempt.Delivery;
        if (!string.Equals(delivery.Endpoint.Provider, WebPushConstants.Provider, StringComparison.Ordinal)) {
            return new PushNotSent(TransportStatus.Rejected, "provider-mismatch");
        }

        var payload = delivery.Content;
        if (!SupportsContent(payload)) {
            return new PushNotSent(TransportStatus.Rejected, "unsupported_content");
        }

        var configuration = options.Value;
        if (configuration.TokenLifetime <= TimeSpan.Zero || configuration.TokenLifetime > WebPushOptions.MaxTokenLifetime) {
            return new PushNotSent(TransportStatus.Rejected, "invalid_vapid_token_lifetime");
        }

        if (!IsValidTopic(delivery.Options.CollapseKey)) {
            return new PushNotSent(TransportStatus.Rejected, "invalid_topic");
        }

        if (payload.Bytes.Length > WebPushEncryption.MaxPayloadLength) {
            return new PushNotSent(TransportStatus.Rejected, "payload_too_large");
        }

        ECDsa? signing;
        try {
            signing = LoadSigningKey(configuration);
        } catch (Exception exception) when (exception is FormatException or CryptographicException) {
            return new PushNotSent(TransportStatus.Rejected, "invalid_vapid_configuration");
        }

        if (signing is null) {
            return new PushNotSent(TransportStatus.Rejected, "missing_vapid_configuration");
        }

        using (signing) {
            var (target, initialFailure) = await ReadBindingAsync(delivery, ct);
            if (initialFailure is not null) {
                return initialFailure;
            }
            if (target is null) {
                return new PushNotSent(TransportStatus.Revoked, "binding_changed");
            }

            if (_bindings.ReadBinding(target) is not { } binding || !WebPushRegistrationValidator.TryAddress(binding.Address, out var endpoint)) {
                return new PushNotSent(TransportStatus.Rejected, "invalid_endpoint_uri");
            }

            WebPushCredentials? keys;
            if (credentials is null) {
                keys = WebPushRegistrationValidator.ReadCredentials(binding);
            } else {
                for (var refresh = false; ; refresh = true) {
                    try {
                        keys = await credentials.GetAsync(delivery.Endpoint, ct);
                    } catch (Exception) {
                        ct.ThrowIfCancellationRequested();
                        return new PushNotSent(TransportStatus.Rejected, "missing_credentials");
                    }

                    var (current, finalFailure) = await ReadBindingAsync(delivery, ct);
                    if (finalFailure is not null) return finalFailure;
                    if (current is null) return new PushNotSent(TransportStatus.Revoked, "binding_changed");
                    if (StringComparer.Ordinal.Equals(target.ProtectedBinding, current.ProtectedBinding)) break;

                    if (_bindings.ReadBinding(current) is not { } latest
                     || !WebPushRegistrationValidator.TryAddress(latest.Address, out endpoint)) {
                        return new PushNotSent(TransportStatus.Rejected, "invalid_endpoint_uri");
                    }
                    if (refresh) return new PushNotSent(TransportStatus.Rejected, "binding_rotated");
                    target = current;
                }
            }

            if (keys is null
             || string.IsNullOrWhiteSpace(keys.PublicKey)
             || string.IsNullOrWhiteSpace(keys.AuthSecret)) {
                return new PushNotSent(TransportStatus.Rejected, "missing_credentials");
            }

            byte[] encrypted;
            try {
                encrypted = WebPushEncryption.Encrypt(
                    payload.Bytes.Span,
                    Base64UrlEncoder.DecodeBytes(keys.PublicKey),
                    Base64UrlEncoder.DecodeBytes(keys.AuthSecret));
            } catch (Exception exception) when (exception is FormatException or ArgumentException or CryptographicException) {
                return new PushNotSent(TransportStatus.Rejected, "encryption_failed");
            }

            if (delivery.ExpiresAt is not { } expiresAt || expiresAt <= _time.GetUtcNow()) {
                return new PushNotSent(TransportStatus.Expired, PushConstants.TtlElapsed);
            }

            var authorizedAt = _time.GetUtcNow().ToUnixTimeSeconds();
            var authorization = CreateAuthorization(endpoint, signing, configuration);
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.TryAddWithoutValidation("Urgency", UrgencyOf(delivery.Options.Priority));
            if (!string.IsNullOrEmpty(delivery.Options.CollapseKey)) {
                request.Headers.TryAddWithoutValidation("Topic", delivery.Options.CollapseKey);
            }

            request.Headers.TryAddWithoutValidation("Authorization", authorization);

            request.Content = new ByteArrayContent(encrypted);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content.Headers.ContentEncoding.Add("aes128gcm");

            request.Options.Set(PushHttpHandler.Deadline, new PushHttpDeadline(expiresAt, _time, (message, remaining, _) => {
                message.Headers.TryAddWithoutValidation("TTL", (remaining.Ticks / TimeSpan.TicksPerSecond).ToString(CultureInfo.InvariantCulture));
                if (_time.GetUtcNow().ToUnixTimeSeconds() != authorizedAt) {
                    message.Headers.Remove("Authorization");
                    message.Headers.TryAddWithoutValidation("Authorization", CreateAuthorization(endpoint, signing, configuration));
                }
                return ValueTask.CompletedTask;
            }));

            IPushHttpSigner? signer;
            try {
                signer = services.GetKeyedService<IPushHttpSigner>(delivery.Endpoint.Provider);
            } catch (Exception) {
                ct.ThrowIfCancellationRequested();
                return new PushNotSent(TransportStatus.Rejected, "application_signature_unavailable");
            }
            request.Options.Set(PushHttpHandler.BeforeSend, async (body, _, token) => {
                var (current, failure) = await ReadBindingAsync(delivery, token);
                if (failure is not null) return failure;
                if (current is null) return new PushNotSent(TransportStatus.Revoked, "binding_changed");
                if (delivery.RemainingAt(_time.GetUtcNow()) <= TimeSpan.Zero) return new PushNotSent(TransportStatus.Expired, PushConstants.TtlElapsed);
                var refreshed = keys;
                if (!StringComparer.Ordinal.Equals(target.ProtectedBinding, current.ProtectedBinding)) {
                    if (_bindings.ReadBinding(current) is not { } latest || !WebPushRegistrationValidator.TryAddress(latest.Address, out var uri)) {
                        return new PushNotSent(TransportStatus.Rejected, "invalid_endpoint_uri");
                    }
                    if (uri.OriginalString != endpoint.OriginalString) return new PushNotSent(TransportStatus.Revoked, "binding_changed");
                    if (credentials is null) refreshed = WebPushRegistrationValidator.ReadCredentials(latest);
                }

                if (credentials is not null) {
                    try {
                        refreshed = await credentials.GetAsync(delivery.Endpoint, token);
                    } catch (Exception) {
                        token.ThrowIfCancellationRequested();
                        return new PushNotSent(TransportStatus.Rejected, "missing_credentials");
                    }
                    var (confirmed, checkFailure) = await ReadBindingAsync(delivery, token);
                    if (checkFailure is not null) return checkFailure;
                    if (confirmed is null) return new PushNotSent(TransportStatus.Revoked, "binding_changed");
                    if (confirmed.ProtectedBinding != current.ProtectedBinding) return new PushNotSent(TransportStatus.Rejected, "binding_rotated");
                }

                if (refreshed is null || string.IsNullOrWhiteSpace(refreshed.PublicKey) || string.IsNullOrWhiteSpace(refreshed.AuthSecret)) {
                    return new PushNotSent(TransportStatus.Rejected, "missing_credentials");
                }
                if (delivery.RemainingAt(_time.GetUtcNow()) <= TimeSpan.Zero) return new PushNotSent(TransportStatus.Expired, PushConstants.TtlElapsed);
                if (refreshed != keys) {
                    try {
                        var updated = WebPushEncryption.Encrypt(payload.Bytes.Span,
                            Base64UrlEncoder.DecodeBytes(refreshed.PublicKey), Base64UrlEncoder.DecodeBytes(refreshed.AuthSecret));
                        request.Content?.Dispose();
                        request.Content = new ByteArrayContent(updated);
                        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                        request.Content.Headers.ContentEncoding.Add("aes128gcm");
                        body = updated;
                    } catch (Exception error) when (error is FormatException or ArgumentException or CryptographicException) {
                        return new PushNotSent(TransportStatus.Rejected, "encryption_failed");
                    }
                }
                if (signer is not null) {
                    var additional = PushHttpHandler.ApplySignatureAsync(request, signer, body, _time, token);
                    var waited = !additional.IsCompletedSuccessfully;
                    await additional;
                    if (waited) {
                        if (credentials is not null) {
                            try {
                                if (await credentials.GetAsync(delivery.Endpoint, token) != refreshed) {
                                    return new PushNotSent(TransportStatus.Rejected, "credentials_rotated");
                                }
                            } catch (Exception) {
                                token.ThrowIfCancellationRequested();
                                return new PushNotSent(TransportStatus.Rejected, "missing_credentials");
                            }
                        }
                        var (confirmed, checkFailure) = await ReadBindingAsync(delivery, token);
                        if (checkFailure is not null) return checkFailure;
                        if (confirmed is null) return new PushNotSent(TransportStatus.Revoked, "binding_changed");
                        if (confirmed.ProtectedBinding != current.ProtectedBinding) return new PushNotSent(TransportStatus.Rejected, "binding_rotated");
                    }
                }
                return null;
            });
            HttpResponseMessage response;
            try {
                using var client = http.CreateClient(PushConstants.HttpClientName);
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            } catch (PushHttpAdmissionException denied) {
                return denied.Result;
            } catch (PushDestinationDeniedException denied) {
                return new PushNotSent(
                    denied.Reason == PushConstants.TtlElapsed ? TransportStatus.Expired : TransportStatus.Rejected,
                    denied.Reason);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch (PushResponseBodyException error) {
                response = error.CreateHeaderResponse();
            } catch (Exception) {
                return new TransportResult(TransportStatus.Unknown, "transport_interrupted");
            }

            using (response) {
                return MapResponse(response);
            }
        }
    }

    private async ValueTask<(SchemataPushSubscription? Target, PushNotSent? Failure)> ReadBindingAsync(
        PushDelivery delivery, CancellationToken ct
    ) {
        ct.ThrowIfCancellationRequested();
        try {
            var target = await subscriptions.FindAsync(delivery.Endpoint, ct);
            ct.ThrowIfCancellationRequested();
            if (target is null || !ISubscriptionTargets.IsInAudience(target, delivery.Audience)) return (null, null);
            return target.Paused ? (null, new(TransportStatus.Skipped, PushConstants.SubscriptionPaused)) : (target, null);
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            return (null, new(TransportStatus.Rejected, PushConstants.TargetCheckFailed));
        }
    }

    internal static bool SupportsContent(PushContent content) {
        return (content.Contract, content.MediaType) switch {
            (PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream) => true,
            (PushConstants.Content.Text, PushConstants.MediaTypes.PlainText)    => true,
            (PushConstants.Content.Json, PushConstants.MediaTypes.Json)         => true,
            _                                                                   => false,
        };
    }

    private TransportResult MapResponse(HttpResponseMessage response) {
        if (response.IsSuccessStatusCode) {
            return new TransportResult(TransportStatus.Accepted, Receipt: SanitizeReceipt(response.Headers.Location));
        }

        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) {
            return new TransportResult(TransportStatus.Expired, "subscription_expired");
        }

        if (response.StatusCode == (HttpStatusCode)429) {
            return new TransportResult(TransportStatus.TransientFailure, "throttled", RetryAt: ParseRetryAfter(response.Headers.RetryAfter));
        }

        if (response.StatusCode == HttpStatusCode.ServiceUnavailable) {
            return new TransportResult(TransportStatus.TransientFailure, "service_unavailable", RetryAt: ParseRetryAfter(response.Headers.RetryAfter));
        }

        if ((int)response.StatusCode >= 500) {
            return new TransportResult(TransportStatus.Unknown, "upstream_outcome_unknown");
        }

        if (response.StatusCode == HttpStatusCode.RequestEntityTooLarge) {
            return new TransportResult(TransportStatus.Rejected, "payload_too_large");
        }

        return new TransportResult(TransportStatus.Rejected, "request_rejected");
    }

    private DateTimeOffset? ParseRetryAfter(RetryConditionHeaderValue? header) {
        if (header is null) {
            return null;
        }

        if (header.Delta is { } delta && delta > TimeSpan.Zero) {
            return _time.GetUtcNow() + delta;
        }

        if (header.Date is { } date) {
            return date.ToUniversalTime();
        }

        return null;
    }

    private static string? SanitizeReceipt(Uri? location) {
        if (location is null || location.IsAbsoluteUri) {
            return null;
        }

        var raw = location.OriginalString;
        if (string.IsNullOrWhiteSpace(raw)
         || raw.Length > 256
         || raw.StartsWith("//", StringComparison.Ordinal)
         || raw.Contains('?', StringComparison.Ordinal)
         || raw.Contains('#', StringComparison.Ordinal)
         || raw.Contains('@', StringComparison.Ordinal)
         || raw.Contains("://", StringComparison.Ordinal)) {
            return null;
        }

        foreach (var c in raw) {
            if (char.IsControl(c) || char.IsWhiteSpace(c)) {
                return null;
            }
        }

        return raw;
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
            throw new FormatException("VapidPublicKey must be a base64url-encoded 65-octet X9.62 uncompressed P-256 point.");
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
            PushPriority.Low    => "low",
            PushPriority.High   => "high",
            PushPriority.Urgent => "high",
            _                   => "normal",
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
