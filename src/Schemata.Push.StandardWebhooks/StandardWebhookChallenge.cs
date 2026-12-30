using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace Schemata.Push.StandardWebhooks;

/// <summary>Internal WEV challenge generation, asymmetric derivation, and constant-time response matching.</summary>
internal static class StandardWebhookChallenge
{
    private const int ChallengeRandomBytes = 32;

    /// <summary>Generates a fresh 32-byte cryptographically random Base64 challenge string.</summary>
    internal static string Create() {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(ChallengeRandomBytes));
    }

    /// <summary>Derives the expected WEV <c>v2a</c> challenge response from the raw 32-byte Ed25519 public key and endpoint ID.</summary>
    internal static string ForPublicKey(ReadOnlySpan<byte> publicKey, string endpointId, string challenge) {
        if (publicKey.Length != StandardWebhookConstants.V2aPublicKeyBytes) {
            throw new StandardWebhookProtocolException("invalid-public-key");
        }

        if (!StandardWebhookRequest.IsValidProtocolId(endpointId)) {
            throw new StandardWebhookProtocolException("invalid-endpoint-id");
        }

        if (!StandardWebhookRequest.IsValidChallenge(challenge)) {
            throw new StandardWebhookProtocolException("invalid-challenge");
        }

        Span<byte> material = stackalloc byte[StandardWebhookConstants.V2aPublicKeyBytes + 1 + endpointId.Length];
        publicKey.CopyTo(material);
        material[StandardWebhookConstants.V2aPublicKeyBytes] = (byte)'.';
        Encoding.ASCII.GetBytes(endpointId, material[(StandardWebhookConstants.V2aPublicKeyBytes + 1)..]);

        Span<byte> derived = stackalloc byte[32];
        HMACSHA256.HashData(material, "wev-v1"u8, derived);
        try {
            return StandardWebhookConstants.Schemes.V2a
                 + ","
                 + Convert.ToBase64String(HMACSHA256.HashData(derived, Encoding.ASCII.GetBytes(challenge)));
        } finally {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    /// <summary>
    ///     Matches an HTTP 2xx response containing exactly one <c>webhook-challenge-response</c>
    ///     header against <paramref name="expected" /> in constant time without trimming, splitting,
    ///     case-folding, or Base64 decoding.
    /// </summary>
    internal static bool Matches(HttpResponseMessage response, IReadOnlyList<string> expected) {
        if (response is null
         || expected is null
         || expected.Count == 0
         || !response.IsSuccessStatusCode
         || !response.Headers.NonValidated.TryGetValues(StandardWebhookConstants.Headers.ChallengeResponse, out var values)
         || values.Count != 1) {
            return false;
        }

        using var enumerator = values.GetEnumerator();
        if (!enumerator.MoveNext()) {
            return false;
        }

        var actual  = Encoding.UTF8.GetBytes(enumerator.Current);
        var matches = false;
        foreach (var value in expected) {
            matches |= CryptographicOperations.FixedTimeEquals(actual, Encoding.UTF8.GetBytes(value));
        }

        return matches;
    }
}
