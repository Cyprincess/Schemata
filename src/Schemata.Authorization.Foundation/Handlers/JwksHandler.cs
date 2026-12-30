#nullable enable

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Schemata.Abstractions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Caching.Skeleton;
using Schemata.Security.Foundation;
using Schemata.Security.Foundation.Services;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Handlers;

/// <summary>
///     JWKS endpoint per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc7517.html">RFC 7517: JSON Web Key (JWK)</seealso>.
///     Publishes public verification keys before, during, and after signing, and
///     public encryption keys while their corresponding decryption keys are active.
/// </summary>
public sealed class JwksHandler<TSecurity>(
    ISecurityStore<TSecurity>              securities,
    IHttpClientFactory                     http,
    ICacheProvider                         cache,
    IOptions<SchemataSecurityOptions>      security,
    IOptions<SchemataAuthorizationOptions> options,
    TimeProvider?                          time = null
) where TSecurity : SchemataSecurity, new()
{
    private const int MaxCacheSeconds = 5 * 60;

    /// <summary>Returns the JSON Web Key Set for tokens issued by this OP.</summary>
    /// <param name="ct">A cancellation token.</param>
    public async Task<AuthorizationResult> ExecuteAsync(CancellationToken ct = default) =>
        (await GetDocumentAsync(ct)).Result;

    internal async Task<(AuthorizationResult Result, long MaxAgeSeconds)> GetDocumentAsync(CancellationToken ct) {
        var clock = time ?? TimeProvider.System;
        var now = clock.GetUtcNow();
        var retention = security.Value.RetiredKeyRetention;
        var issuer = options.Value.Issuer ?? throw new InvalidOperationException("The authorization issuer is not configured.");
        var parent = SecurityParents.Issuer(issuer);
        var signingRows = await CollectPublishedRowsAsync(parent, SecurityConstants.Usages.Signing, now, retention, ct);

        if (signingRows.Count == 0) {
            throw new InvalidOperationException(
                string.Format(AuthorizationResources.GetResourceString(AuthorizationResources.NOT_CONFIGURED), "Signing key"));
        }

        var encryptionRows = await CollectPublishedRowsAsync(parent, SecurityConstants.Usages.Encryption, now, retention, ct);

        var entries = new List<JwkEntry>(signingRows.Count + encryptionRows.Count);
        DateTime? nextRetirement = null;
        using var client = http.CreateClient(SecurityKeyMaterialExtensions.HttpClientName);
        foreach (var row in signingRows) {
            if (row.Kind == SecurityConstants.Kinds.Secret) continue;

            using var material = await row.ToKeyMaterialAsync(client, cache, security.Value, ct);
            if (material is not null) {
                AddPublicEntries(entries, material, JsonWebKeyUseNames.Sig, SecurityKeyAdapter.ToSigningAlgorithm(row.Algorithm));
            }
        }

        foreach (var row in encryptionRows) {
            if (row.Kind != SecurityConstants.Kinds.PrivateKey
                || SecurityKeyAdapter.ToEncryptionAlgorithm(row.Algorithm) is not { } algorithm) {
                continue;
            }

            using var material = row.ToInlineKeyMaterial();
            if (material is not null && RequestObjectDecrypter<TSecurity>.CreateDecryptionKey(material, algorithm) is not null) {
                AddPublicEntries(entries, material, JsonWebKeyUseNames.Enc, algorithm);
                if (row.RetirementTime is { } retirement && (nextRetirement is null || retirement < nextRetirement)) {
                    nextRetirement = retirement;
                }
            }
        }

        var maxAge = Math.Min(MaxCacheSeconds, retention.TotalSeconds);
        if (nextRetirement is { } cutoff) {
            maxAge = Math.Min(maxAge, (cutoff - clock.GetUtcNow().UtcDateTime).TotalSeconds);
        }
        return (AuthorizationResult.Content(new Dictionary<string, object> { ["keys"] = entries }),
            (long)Math.Max(0, maxAge));
    }

    private static void AddPublicEntries(List<JwkEntry> entries, SchemataKeyMaterial material, string use, string? algorithm) {
        foreach (var jwk in SecurityKeyAdapter.ToJsonWebKeySet([material]).Keys) {
            var effectiveAlgorithm = jwk.Alg ?? algorithm;
            if (jwk is not ({ Kty: "RSA", N.Length: > 0, E.Length: > 0 }
                         or { Kty: "EC", Crv.Length: > 0, X.Length: > 0, Y.Length: > 0 })
                || !string.IsNullOrEmpty(jwk.Use) && jwk.Use != use
                || use == JsonWebKeyUseNames.Sig && (!CanVerify(jwk, effectiveAlgorithm)
                                                 || jwk.KeyOps.Count > 0 && !jwk.KeyOps.Contains("verify"))) {
                continue;
            }

            entries.Add(new() {
                Kty = jwk.Kty,
                Use = use,
                Alg = effectiveAlgorithm,
                Kid = jwk.Kid ?? (material.Material is SecurityKeyMaterial.JwkJson ? material.Security.Kid : null),
                N   = jwk.N,
                E   = jwk.E,
                Crv = jwk.Crv,
                X   = jwk.X,
                Y   = jwk.Y,
            });
        }
    }

    private static bool CanVerify(JsonWebKey key, string? algorithm) => key.Kty switch {
        "RSA" => algorithm is null or SigningAlgorithms.RsaSha256 or SigningAlgorithms.RsaSha384 or SigningAlgorithms.RsaSha512
                                or SigningAlgorithms.RsaPssSha256 or SigningAlgorithms.RsaPssSha384 or SigningAlgorithms.RsaPssSha512,
        "EC" => key.Crv switch {
            "P-256" => algorithm is null or SigningAlgorithms.EcdsaSha256,
            "P-384" => algorithm is null or SigningAlgorithms.EcdsaSha384,
            "P-521" => algorithm is null or SigningAlgorithms.EcdsaSha512,
            _ => false,
        },
        _ => false,
    };

    private async Task<List<TSecurity>> CollectPublishedRowsAsync(
        string            parent,
        string            usage,
        DateTimeOffset    now,
        TimeSpan          retention,
        CancellationToken ct
    ) {
        var rows = new List<TSecurity>();
        await foreach (var row in securities.ListByParentAsync(parent, null, usage, null, ct)) {
            if (SecurityKeyLifecycle.CanPublish(row, now, retention)) {
                rows.Add(row);
            }
        }

        return rows;
    }

    private sealed class JwkEntry
    {
        [JsonPropertyName(JsonWebKeyParameterNames.Kty)]
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public string? Kty { get; set; }

        [JsonPropertyName(JsonWebKeyParameterNames.Use)]
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public string? Use { get; set; }

        [JsonPropertyName(JsonWebKeyParameterNames.Alg)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Alg { get; set; }

        [JsonPropertyName(JsonWebKeyParameterNames.Kid)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Kid { get; set; }

        [JsonPropertyName(JsonWebKeyParameterNames.N)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? N { get; set; }

        [JsonPropertyName(JsonWebKeyParameterNames.E)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? E { get; set; }

        [JsonPropertyName(JsonWebKeyParameterNames.Crv)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Crv { get; set; }

        [JsonPropertyName(JsonWebKeyParameterNames.X)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? X { get; set; }

        [JsonPropertyName(JsonWebKeyParameterNames.Y)]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Y { get; set; }
    }
}
