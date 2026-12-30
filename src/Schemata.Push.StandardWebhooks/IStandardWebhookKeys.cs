using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.StandardWebhooks;

/// <summary>Optional external signing key lookup scoped to one authorized endpoint version.</summary>
public interface IStandardWebhookKeys
{
    /// <summary>Returns the currently active signing key snapshot for <paramref name="endpoint" />, or <see langword="null" /> when unavailable.</summary>
    ValueTask<StandardWebhookKeySet?> GetAsync(PushEndpoint endpoint, CancellationToken ct = default);
}

internal sealed class ManagedWebhookKeys(StandardWebhookKeySet keys) : IDisposable
{
    private const string Secret = "whsec";

    internal StandardWebhookKeySet KeySet { get; } = keys;

    internal static ManagedWebhookKeys? Read(PushBindingMaterial material, Guid revision) {
        if (material.Credentials is not { Count: > 0 } credentials) return null;

        var primary = ReadKey(Secret);
        if (credentials.Count == 1) return new ManagedWebhookKeys(new(revision, primary, []));

        var overlap = new IStandardWebhookKey[credentials.Count - 1];
        var count = 0;
        try {
            for (; count < overlap.Length; count++) {
                overlap[count] = ReadKey(Secret + "." + (count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            return new ManagedWebhookKeys(new(revision, primary, overlap));
        } catch {
            primary.Dispose();
            for (var i = 0; i < count; i++) ((StandardWebhookHmacKey)overlap[i]).Dispose();
            throw;
        }

        StandardWebhookHmacKey ReadKey(string id) {
            if (!credentials.TryGetValue(id, out var encoded) || encoded is null) {
                throw new StandardWebhookProtocolException("invalid-signing-keys");
            }
            try {
                return StandardWebhookHmacKey.FromEncodedSecret(id, encoded);
            } catch (ArgumentException) {
                throw new StandardWebhookProtocolException("invalid-signing-keys");
            }
        }
    }

    public void Dispose() {
        ((StandardWebhookHmacKey)KeySet.Current).Dispose();
        foreach (var key in KeySet.Overlap) ((StandardWebhookHmacKey)key).Dispose();
    }
}

/// <summary>Short-lived signing key snapshot containing the primary key and ordered overlap keys.</summary>
/// <param name="Revision">Application key-ring revision used for atomic verification checks.</param>
/// <param name="Current">The primary active signing key emitted first in <c>webhook-signature</c>.</param>
/// <param name="Overlap">Still-valid overlap keys emitted in configuration order when rotation is enabled.</param>
public sealed record StandardWebhookKeySet(
    Guid                                 Revision,
    IStandardWebhookKey                  Current,
    IReadOnlyList<IStandardWebhookKey>   Overlap
);

/// <summary>Base process-local signing key capability; <see cref="Id" /> is never transmitted or persisted.</summary>
public interface IStandardWebhookKey
{
    /// <summary>Process-local identifier unique within the endpoint's active key ring.</summary>
    string Id { get; }
}

/// <summary>Symmetric <c>v1</c> HMAC-SHA256 signing capability.</summary>
public interface IStandardWebhookV1Key : IStandardWebhookKey
{
    /// <summary>Computes the 32-byte HMAC-SHA256 over <paramref name="prefix" /> followed by <paramref name="body" />.</summary>
    ValueTask<ReadOnlyMemory<byte>> SignHmacAsync(
        ReadOnlyMemory<byte> prefix,
        ReadOnlyMemory<byte> body,
        CancellationToken    ct = default
    );
}

/// <summary>Optional symmetric <c>v1</c> capability supporting WEV challenge derivation without exporting secrets.</summary>
public interface IStandardWebhookV1VerificationKey : IStandardWebhookV1Key
{
    /// <summary>Computes the 32-byte WEV <c>v1</c> challenge proof over the ASCII Base64 <paramref name="challenge" />.</summary>
    ValueTask<ReadOnlyMemory<byte>> ChallengeMacAsync(string challenge, CancellationToken ct = default);
}

/// <summary>Asymmetric <c>v2a</c> pure Ed25519 signing capability backed by an application signer or KMS.</summary>
public interface IStandardWebhookV2aKey : IStandardWebhookKey
{
    /// <summary>Raw 32-byte Ed25519 public key associated with this signer.</summary>
    ReadOnlyMemory<byte> PublicKey { get; }

    /// <summary>Signs the raw 32-byte SHA-256 <paramref name="digest" /> using pure Ed25519 (not Ed25519ph) and returns the 64-byte signature.</summary>
    ValueTask<ReadOnlyMemory<byte>> SignPureEd25519Async(ReadOnlyMemory<byte> digest, CancellationToken ct = default);
}

/// <summary>
///     Optional in-process <see cref="IStandardWebhookV1VerificationKey" /> holding an owned copy of
///     a symmetric secret (24–64 bytes) and zeroing it on disposal.
/// </summary>
public sealed class StandardWebhookHmacKey : IStandardWebhookV1VerificationKey, IDisposable
{
    private readonly byte[] _secret;
    private          bool   _disposed;

    /// <summary>Creates a symmetric signing key by copying <paramref name="secret" /> (24–64 bytes).</summary>
    public StandardWebhookHmacKey(string id, ReadOnlySpan<byte> secret) {
        ValidateKeyId(id);
        if (secret.Length < StandardWebhookConstants.MinSecretBytes
         || secret.Length > StandardWebhookConstants.MaxSecretBytes) {
            throw new ArgumentOutOfRangeException(
                nameof(secret),
                $"Standard Webhooks symmetric secrets must be between {StandardWebhookConstants.MinSecretBytes} and {StandardWebhookConstants.MaxSecretBytes} bytes.");
        }

        Id      = id;
        _secret = secret.ToArray();
    }

    /// <inheritdoc />
    public string Id { get; }

    /// <summary>Creates a symmetric signing key from a <c>whsec_</c>-prefixed Base64 secret string.</summary>
    public static StandardWebhookHmacKey FromEncodedSecret(string id, string secret) {
        ValidateKeyId(id);
        if (string.IsNullOrEmpty(secret)
         || !secret.StartsWith(StandardWebhookConstants.Prefixes.Secret, StringComparison.Ordinal)) {
            throw new ArgumentException("Standard Webhooks secrets must start with 'whsec_'.", nameof(secret));
        }

        var encoded = secret[StandardWebhookConstants.Prefixes.Secret.Length..];
        if (!TryDecodeStrictBase64(encoded, out var decoded)) {
            throw new ArgumentException("Standard Webhooks secret is not valid Base64.", nameof(secret));
        }

        try {
            return new StandardWebhookHmacKey(id, decoded);
        } finally {
            CryptographicOperations.ZeroMemory(decoded);
        }
    }

    /// <summary>Decodes a <c>whpk_</c>-prefixed Base64 Ed25519 public key into its raw 32-byte representation.</summary>
    public static byte[] DecodePublicKey(string encodedPublicKey) {
        if (string.IsNullOrEmpty(encodedPublicKey)
         || !encodedPublicKey.StartsWith(StandardWebhookConstants.Prefixes.PublicKey, StringComparison.Ordinal)) {
            throw new ArgumentException("Standard Webhooks public keys must start with 'whpk_'.", nameof(encodedPublicKey));
        }

        var encoded = encodedPublicKey[StandardWebhookConstants.Prefixes.PublicKey.Length..];
        if (!TryDecodeStrictBase64(encoded, out var decoded)
         || decoded.Length != StandardWebhookConstants.V2aPublicKeyBytes) {
            throw new ArgumentException("Standard Webhooks public key must decode to 32 raw bytes.", nameof(encodedPublicKey));
        }

        return decoded;
    }

    /// <inheritdoc />
    public ValueTask<ReadOnlyMemory<byte>> SignHmacAsync(
        ReadOnlyMemory<byte> prefix,
        ReadOnlyMemory<byte> body,
        CancellationToken    ct = default
    ) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, _secret);
        mac.AppendData(prefix.Span);
        mac.AppendData(body.Span);
        return ValueTask.FromResult<ReadOnlyMemory<byte>>(mac.GetHashAndReset());
    }

    /// <inheritdoc />
    public ValueTask<ReadOnlyMemory<byte>> ChallengeMacAsync(string challenge, CancellationToken ct = default) {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(challenge)) {
            throw new ArgumentException("Challenge must be non-empty.", nameof(challenge));
        }

        Span<byte> derived = stackalloc byte[32];
        HMACSHA256.HashData(_secret, "wev-v1"u8, derived);
        try {
            var proof = HMACSHA256.HashData(derived, Encoding.ASCII.GetBytes(challenge));
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(proof);
        } finally {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    /// <inheritdoc />
    public void Dispose() {
        if (_disposed) {
            return;
        }

        _disposed = true;
        CryptographicOperations.ZeroMemory(_secret);
    }

    internal static void ValidateKeyId(string id) {
        if (string.IsNullOrWhiteSpace(id)
         || char.IsWhiteSpace(id[0])
         || char.IsWhiteSpace(id[^1])) {
            throw new ArgumentException("Key identifier must be non-empty without leading or trailing whitespace.", nameof(id));
        }
    }

    internal static bool TryDecodeStrictBase64(string encoded, out byte[] decoded) {
        decoded = [];
        if (encoded.Length == 0 || (encoded.Length & 3) != 0) {
            return false;
        }

        for (var i = 0; i < encoded.Length; i++) {
            var c = encoded[i];
            if (char.IsWhiteSpace(c) || char.IsControl(c)) {
                return false;
            }
        }

        var buffer = new byte[(encoded.Length / 4) * 3];
        if (!Convert.TryFromBase64String(encoded, buffer, out var written)) {
            CryptographicOperations.ZeroMemory(buffer);
            return false;
        }

        decoded = buffer.AsSpan(0, written).ToArray();
        CryptographicOperations.ZeroMemory(buffer);
        return true;
    }
}
