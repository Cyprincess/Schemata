#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton;
using Schemata.Security.Foundation;
using Schemata.Security.Foundation.Services;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>Decrypts nested request objects with the issuer's current and retained encryption keys.</summary>
public sealed class RequestObjectDecrypter<TSecurity>(
    IOptions<JwtSecuredAuthorizationRequestsOptions> options,
    IOptions<SchemataAuthorizationOptions> server,
    IOptions<SchemataSecurityOptions> security,
    ISecurityStore<TSecurity> securities,
    TimeProvider? time = null
) where TSecurity : SchemataSecurity, new()
{
    private static readonly CryptoProviderFactory NoProviderCache = new() { CacheSignatureProviders = false };
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Decrypts a nested Request Object using an eligible issuer key and the negotiated algorithms.</summary>
    /// <param name="assertion">Compact encrypted Request Object.</param>
    /// <param name="application">Client for which the encryption settings apply.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The inner compact Request Object.</returns>
    public async Task<string> DecryptAsync(
        string assertion,
        SchemataApplication application,
        CancellationToken ct = default
    ) {
        var keys = new List<SecurityKey>();
        try {
            JsonWebToken jwt;
            try {
                jwt = new(assertion);
            } catch (Exception error) when (error is ArgumentException or SecurityTokenMalformedException) {
                throw InvalidRequestObject();
            }

            using var header = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(jwt.EncodedHeader));
            if (!TryReadHeader(header.RootElement, "alg", out var alg)
                || !TryReadHeader(header.RootElement, "enc", out var enc)
                || header.RootElement.TryGetProperty("cty", out var cty)
                && (cty.ValueKind != JsonValueKind.String
                    || !string.Equals(cty.GetString(), "JWT", StringComparison.OrdinalIgnoreCase))) {
                throw InvalidRequestObject();
            }

            if (!AllowsEncryption(alg, enc)
                || !string.IsNullOrWhiteSpace(application.RequestObjectEncryptionEnc)
                && string.IsNullOrWhiteSpace(application.RequestObjectEncryptionAlg)) {
                throw InvalidRequestObject();
            }

            if (!string.IsNullOrWhiteSpace(application.RequestObjectEncryptionAlg)) {
                var registeredEnc = application.RequestObjectEncryptionEnc
                    ?? ContentEncryptionAlgorithms.Aes128CbcHmacSha256;
                if (!string.Equals(application.RequestObjectEncryptionAlg, alg, StringComparison.Ordinal)
                    || !string.Equals(registeredEnc, enc, StringComparison.Ordinal)) {
                    throw InvalidRequestObject();
                }
            }

            var kid = header.RootElement.TryGetProperty("kid", out var keyId)
                && keyId.ValueKind == JsonValueKind.String
                ? keyId.GetString()
                : null;
            await foreach (var key in LoadKeysAsync(alg, kid, includeRetained: true, ct)) {
                keys.Add(key);
            }
            if (keys.Count == 0) {
                throw InvalidRequestObject();
            }

            var signed = new JsonWebTokenHandler().DecryptToken(jwt, new() {
                TokenDecryptionKeys = keys,
                ValidateAudience = false,
                ValidateIssuer = false,
                ValidateLifetime = false,
            });
            if (signed.Count(character => character == '.') != 2) {
                throw InvalidRequestObject();
            }

            return signed;
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (OAuthException) {
            throw;
        } catch (Exception error) when (error is ArgumentException
            or CryptographicException
            or FormatException
            or InvalidOperationException
            or JsonException
            or NotSupportedException
            or SecurityTokenException) {
            throw InvalidRequestObject();
        } finally {
            DisposeKeys(keys);
        }
    }

    /// <summary>Lists the configured key-management algorithms served by active issuer keys.</summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<string>> GetSupportedAlgorithmsAsync(CancellationToken ct = default) {
        var supported = new List<string>();
        foreach (var algorithm in options.Value.EncryptionAlgorithms.OrderBy(value => value, StringComparer.Ordinal)) {
            if (await HasActiveKeyAsync(algorithm, ct)) {
                supported.Add(algorithm);
            }
        }
        return supported;
    }

    internal async Task<bool> SupportsRegistrationAsync(string algorithm, string method, CancellationToken ct) {
        return AllowsEncryption(algorithm, method) && await HasActiveKeyAsync(algorithm, ct);
    }

    private bool AllowsEncryption(string algorithm, string method) =>
        options.Value.EncryptionAlgorithms.Contains(algorithm) && options.Value.ContentEncryptionAlgorithms.Contains(method);

    private async Task<bool> HasActiveKeyAsync(string algorithm, CancellationToken ct) {
        await foreach (var key in LoadKeysAsync(algorithm, null, includeRetained: false, ct)) {
            DisposeKey(key);
            return true;
        }
        return false;
    }

    private async IAsyncEnumerable<SecurityKey> LoadKeysAsync(
        string algorithm,
        string? kid,
        bool includeRetained,
        [EnumeratorCancellation] CancellationToken ct
    ) {
        var issuer = server.Value.Issuer ?? throw new InvalidOperationException("The authorization issuer is not configured.");
        var now = _time.GetUtcNow();
        await foreach (var row in securities.ListByParentAsync(
                           SecurityParents.Issuer(issuer), null, SecurityConstants.Usages.Encryption,
                           includeRetained ? null : SecurityConstants.Statuses.Valid, ct)) {
            if (row.Status != SecurityConstants.Statuses.Valid
                && (!includeRetained || !SecurityKeyLifecycle.IsRetained(row, now, security.Value.RetiredKeyRetention))
                || !string.Equals(SecurityKeyAdapter.ToEncryptionAlgorithm(row.Algorithm), algorithm, StringComparison.Ordinal)
                || !string.IsNullOrEmpty(kid) && !string.Equals(row.Kid, kid, StringComparison.Ordinal)) {
                continue;
            }

            var material = row.ToInlineKeyMaterial();
            if (material is null) continue;

            var key = CreateDecryptionKey(material, algorithm);
            if (key is null) {
                material.Dispose();
                continue;
            }

            yield return key;
        }
    }

    internal static SecurityKey? CreateDecryptionKey(SchemataKeyMaterial material, string algorithm) {
        if (material.Material is not (SecurityKeyMaterial.RsaKey or SecurityKeyMaterial.EcKey or SecurityKeyMaterial.Symmetric)
            || SecurityKeyAdapter.ToSecurityKey(material) is not { } key
            || key is AsymmetricSecurityKey { PrivateKeyStatus: not PrivateKeyStatus.Exists }) {
            return null;
        }

        try {
            var provider = NoProviderCache.CreateKeyWrapProviderForUnwrap(key, algorithm);
            NoProviderCache.ReleaseKeyWrapProvider(provider);
        } catch (Exception error) when (error is ArgumentException or CryptographicException or NotSupportedException) {
            return null;
        }

        key.CryptoProviderFactory = NoProviderCache;
        return key;
    }

    private static bool TryReadHeader(JsonElement header, string name, out string value) {
        if (header.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.String
            && element.GetString() is { Length: > 0 } text) {
            value = text;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static void DisposeKeys(IEnumerable<SecurityKey> keys) {
        foreach (var key in keys) {
            DisposeKey(key);
        }
    }

    private static void DisposeKey(SecurityKey key) {
        switch (key) {
            case RsaSecurityKey { Rsa: { } rsa }:
                rsa.Dispose();
                break;
            case ECDsaSecurityKey { ECDsa: { } ec }:
                ec.Dispose();
                break;
        }
    }

    private static OAuthException InvalidRequestObject() {
        return new(OAuthErrors.InvalidRequestObject, AuthorizationResources.INVALID_REQUEST_OBJECT);
    }
}
