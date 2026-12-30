using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Schemata.Push.StandardWebhooks;

/// <summary>Validates active webhook key rings and produces <c>webhook-signature</c> headers.</summary>
public sealed class StandardWebhookSigning(IOptions<StandardWebhookSigningOptions>? options = null)
{
    private readonly StandardWebhookSigningOptions _options = options?.Value ?? new StandardWebhookSigningOptions();

    internal StandardWebhookSigning(StandardWebhookSigningOptions options)
        : this(Options.Create(options)) {
    }

    internal readonly record struct SelectedKey(IStandardWebhookKey Key, string Scheme);

    internal IReadOnlyList<SelectedKey> Select(StandardWebhookKeySet keys) {
        if (keys is null || keys.Current is null || keys.Overlap is null) {
            throw new StandardWebhookProtocolException("missing-signing-keys");
        }

        if (keys.Overlap.Count == 0) {
            return [SelectKey(keys.Current)];
        }

        if (!_options.EnableRotation) {
            throw new StandardWebhookProtocolException("rotation-not-enabled");
        }

        var selected = new SelectedKey[1 + keys.Overlap.Count];
        selected[0] = SelectKey(keys.Current);
        var ids = new HashSet<string>(StringComparer.Ordinal) { selected[0].Key.Id };
        for (var i = 0; i < keys.Overlap.Count; i++) {
            var entry = SelectKey(keys.Overlap[i]);
            if (!ids.Add(entry.Key.Id)) {
                throw new StandardWebhookProtocolException("duplicate-key-id");
            }

            selected[i + 1] = entry;
        }

        return selected;
    }

    /// <summary>Computes the space-delimited <c>webhook-signature</c> header for <paramref name="keys" />.</summary>
    public async ValueTask<string> SignAsync(
        StandardWebhookKeySet keys,
        string                endpointId,
        string                messageId,
        string                timestamp,
        ReadOnlyMemory<byte>  body,
        CancellationToken     ct = default,
        string?               challenge = null
    ) {
        ct.ThrowIfCancellationRequested();

        if (!StandardWebhookRequest.IsValidProtocolId(endpointId)) {
            throw new StandardWebhookProtocolException("invalid-endpoint-id");
        }

        if (!StandardWebhookRequest.IsValidProtocolId(messageId)) {
            throw new StandardWebhookProtocolException("invalid-message-id");
        }

        if (string.IsNullOrEmpty(timestamp)
         || !long.TryParse(timestamp, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) {
            throw new StandardWebhookProtocolException("invalid-timestamp");
        }

        var selected = Select(keys);
        if (challenge is not null) {
            foreach (var (key, _) in selected) {
                if (key is IStandardWebhookV1Key and not IStandardWebhookV1VerificationKey) {
                    throw new StandardWebhookProtocolException(StandardWebhookConstants.VerificationKeyUnsupported);
                }
            }
        }

        ReadOnlyMemory<byte>? v1Prefix  = null;
        ReadOnlyMemory<byte>? v2aDigest = null;
        var                   parts     = new string[selected.Count];

        for (var i = 0; i < selected.Count; i++) {
            ct.ThrowIfCancellationRequested();
            var (key, scheme) = selected[i];

            ReadOnlyMemory<byte> signature;
            if (key is IStandardWebhookV1Key v1) {
                v1Prefix ??= Encoding.ASCII.GetBytes($"{messageId}.{timestamp}.");
                signature  = await SignV1Async(v1, v1Prefix.Value, body, ct);
            } else {
                v2aDigest ??= ComputeV2aDigest(endpointId, messageId, timestamp, body);
                signature   = await SignV2aAsync((IStandardWebhookV2aKey)key, v2aDigest.Value, ct);
            }

            parts[i] = $"{scheme},{Convert.ToBase64String(signature.Span)}";
        }

        return string.Join(' ', parts);
    }

    internal static byte[] ComputeV2aDigest(
        string               endpointId,
        string               messageId,
        string               timestamp,
        ReadOnlyMemory<byte> body
    ) {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes($"{endpointId}.{messageId}.{timestamp}."));
        hash.AppendData(body.Span);
        return hash.GetHashAndReset();
    }

    private SelectedKey SelectKey(IStandardWebhookKey? key) {
        if (key is null) {
            throw new StandardWebhookProtocolException("missing-signing-keys");
        }

        if (string.IsNullOrWhiteSpace(key.Id)
         || char.IsWhiteSpace(key.Id[0])
         || char.IsWhiteSpace(key.Id[^1])) {
            throw new StandardWebhookProtocolException("invalid-key-id");
        }

        return new SelectedKey(key, ResolveScheme(key));
    }

    private string ResolveScheme(IStandardWebhookKey key) {
        switch (key) {
            case IStandardWebhookV1Key when key is IStandardWebhookV2aKey:
                throw new StandardWebhookProtocolException("ambiguous-key-scheme");

            case IStandardWebhookV1Key:
                return _options.EnableV1
                    ? StandardWebhookConstants.Schemes.V1
                    : throw new StandardWebhookProtocolException("scheme-not-enabled");

            case IStandardWebhookV2aKey v2a:
                if (v2a.PublicKey.Length != StandardWebhookConstants.V2aPublicKeyBytes) {
                    throw new StandardWebhookProtocolException("invalid-public-key");
                }

                return _options.EnableV2a
                    ? StandardWebhookConstants.Schemes.V2a
                    : throw new StandardWebhookProtocolException("scheme-not-enabled");

            default:
                throw new StandardWebhookProtocolException("unsupported-key");
        }
    }

    private static async ValueTask<ReadOnlyMemory<byte>> SignV1Async(
        IStandardWebhookV1Key key,
        ReadOnlyMemory<byte>  prefix,
        ReadOnlyMemory<byte>  body,
        CancellationToken     ct
    ) {
        ReadOnlyMemory<byte> signature;
        try {
            signature = await key.SignHmacAsync(prefix, body, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (StandardWebhookProtocolException) {
            throw;
        } catch (Exception) {
            throw new StandardWebhookProtocolException("signing-failed");
        }

        if (signature.Length != StandardWebhookConstants.V1SignatureBytes) {
            throw new StandardWebhookProtocolException("invalid-signature-length");
        }

        return signature;
    }

    private static async ValueTask<ReadOnlyMemory<byte>> SignV2aAsync(
        IStandardWebhookV2aKey key,
        ReadOnlyMemory<byte>   digest,
        CancellationToken      ct
    ) {
        ReadOnlyMemory<byte> signature;
        try {
            signature = await key.SignPureEd25519Async(digest, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (StandardWebhookProtocolException) {
            throw;
        } catch (Exception) {
            throw new StandardWebhookProtocolException("signing-failed");
        }

        if (signature.Length != StandardWebhookConstants.V2aSignatureBytes) {
            throw new StandardWebhookProtocolException("invalid-signature-length");
        }

        return signature;
    }
}
