using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Push.StandardWebhooks;

/// <summary>Safe protocol validation or signing failure carrying only a redacted reason code.</summary>
public sealed class StandardWebhookProtocolException(string reason) : InvalidOperationException(reason)
{
    /// <summary>Safe machine-readable reason code suitable for transport outcomes and diagnostics.</summary>
    public string Reason { get; } = reason;
}

/// <summary>Constructs signed Standard Webhooks HTTP POST requests sharing borrowed immutable payload memory.</summary>
public sealed class StandardWebhookRequest(StandardWebhookSigning signing)
{
    private readonly StandardWebhookSigning _signing = signing ?? throw new ArgumentNullException(nameof(signing));

    /// <summary>
    ///     Validates <paramref name="address" />, identifiers, media type, and active keys, signs the
    ///     exact <paramref name="body" />, and returns a POST request owned by the caller.
    /// </summary>
    public async ValueTask<HttpRequestMessage> CreateAsync(
        Uri                   address,
        string                endpointId,
        string                messageId,
        DateTimeOffset        now,
        string                mediaType,
        ReadOnlyMemory<byte>  body,
        StandardWebhookKeySet keys,
        string?               challenge,
        CancellationToken     ct = default
    ) {
        ct.ThrowIfCancellationRequested();

        ValidateAddress(address);

        if (!IsValidProtocolId(endpointId)) {
            throw new StandardWebhookProtocolException("invalid-endpoint-id");
        }

        if (!IsValidProtocolId(messageId)) {
            throw new StandardWebhookProtocolException("invalid-message-id");
        }

        if (!MediaTypeHeaderValue.TryParse(mediaType, out var contentType)) {
            throw new StandardWebhookProtocolException("invalid-media-type");
        }

        if (challenge is not null && !IsValidChallenge(challenge)) {
            throw new StandardWebhookProtocolException("invalid-challenge");
        }

        var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = await _signing.SignAsync(keys, endpointId, messageId, timestamp, body, ct, challenge);
        ct.ThrowIfCancellationRequested();

        var post = new HttpRequestMessage(HttpMethod.Post, address) {
            Content = new ReadOnlyMemoryContent(body),
        };
        post.Content.Headers.ContentType = contentType;
        post.Headers.Add(StandardWebhookConstants.Headers.Id, messageId);
        post.Headers.Add(StandardWebhookConstants.Headers.Timestamp, timestamp);
        post.Headers.Add(StandardWebhookConstants.Headers.Signature, signature);
        if (challenge is not null) {
            post.Headers.Add(StandardWebhookConstants.Headers.Challenge, challenge);
        }

        return post;
    }

    internal async ValueTask RefreshSignatureAsync(HttpRequestMessage post, string endpointId, string messageId,
                                                    DateTimeOffset now, ReadOnlyMemory<byte> body,
                                                    StandardWebhookKeySet keys, CancellationToken ct, string? challenge = null) {
        var timestamp = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = await _signing.SignAsync(keys, endpointId, messageId, timestamp, body, ct, challenge);
        ct.ThrowIfCancellationRequested();
        post.Headers.Remove(StandardWebhookConstants.Headers.Timestamp);
        post.Headers.Remove(StandardWebhookConstants.Headers.Signature);
        post.Headers.Add(StandardWebhookConstants.Headers.Timestamp, timestamp);
        post.Headers.Add(StandardWebhookConstants.Headers.Signature, signature);
    }

    /// <summary>Checks whether <paramref name="id" /> is 1–128 ASCII letters, digits, <c>_</c>, or <c>-</c>.</summary>
    public static bool IsValidProtocolId(string? id) {
        if (string.IsNullOrEmpty(id) || id.Length > StandardWebhookConstants.MaxProtocolIdLength) {
            return false;
        }

        for (var i = 0; i < id.Length; i++) {
            var c = id[i];
            if (!((c >= 'A' && c <= 'Z')
               || (c >= 'a' && c <= 'z')
               || (c >= '0' && c <= '9')
               || c is '_' or '-')) {
                return false;
            }
        }

        return true;
    }

    internal static void ValidateAddress(Uri? address) {
        if (address is null
         || !address.IsAbsoluteUri
         || !string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
         || !string.IsNullOrEmpty(address.UserInfo)
         || !string.IsNullOrEmpty(address.Fragment)
         || string.IsNullOrWhiteSpace(address.DnsSafeHost)) {
            throw new StandardWebhookProtocolException("invalid-address");
        }
    }

    internal static bool IsValidChallenge(string challenge) {
        if (string.IsNullOrEmpty(challenge)) {
            return false;
        }

        for (var i = 0; i < challenge.Length; i++) {
            var c = challenge[i];
            if (c <= 0x20 || c >= 0x7F) {
                return false;
            }
        }

        return true;
    }
}
