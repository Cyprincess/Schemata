#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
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

namespace Schemata.Authorization.Foundation.Handlers;

/// <summary>
///     JWKS endpoint per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc7517.html">RFC 7517: JSON Web Key (JWK)</seealso>.
///     Publishes the issuer's active and retained public keys. Signing keys are also
///     pre-published while staged. Symmetric signing keeps the set private.
/// </summary>
/// <exception cref="NotSupportedException">A signing row carries no publishable material or
/// cannot be imported under its declared key algorithm.</exception>
public sealed class JwksHandler<TSecurity>(
    ISecurityStore<TSecurity>              securities,
    IHttpClientFactory                     http,
    ICacheProvider                         cache,
    IOptions<SchemataSecurityOptions>      security,
    IOptions<SchemataAuthorizationOptions> options,
    TimeProvider?                          time = null
) where TSecurity : SchemataSecurity, new()
{
    /// <summary>Returns the JSON Web Key Set for tokens issued by this OP.</summary>
    /// <param name="ct">A cancellation token.</param>
    public async Task<AuthorizationResult> ExecuteAsync(CancellationToken ct = default) {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        var issuer = options.Value.Issuer ?? throw new InvalidOperationException("The authorization issuer is not configured.");
        var parent = SecurityParents.Issuer(issuer);
        var signingRows = await CollectPublishedRowsAsync(parent, SecurityConstants.Usages.Signing, now, ct);

        if (signingRows.Count == 0) {
            throw new InvalidOperationException(
                string.Format(AuthorizationResources.GetResourceString(AuthorizationResources.NOT_CONFIGURED), "Signing key"));
        }

        var encryptionRows = await CollectPublishedRowsAsync(parent, SecurityConstants.Usages.Encryption, now, ct);

        var client    = http.CreateClient(SecurityKeyMaterialExtensions.HttpClientName);
        var materials = new List<(SchemataKeyMaterial Material, string Use)>(signingRows.Count + encryptionRows.Count);
        var loaded    = new List<SchemataKeyMaterial>(signingRows.Count + encryptionRows.Count);
        try {
            foreach (var row in signingRows) {
                var material = await row.ToKeyMaterialAsync(client, cache, security.Value, ct)
                            ?? throw new NotSupportedException(
                                string.Format(AuthorizationResources.GetResourceString(AuthorizationResources.NOT_SUPPORTED), row.Kind));
                loaded.Add(material);
                materials.Add((material, JsonWebKeyUseNames.Sig));
            }

            // Symmetric signing keys keep the whole signing set private per RFC 7517 §4.2.
            if (materials.Any(item => item.Material.Material is SecurityKeyMaterial.Symmetric)) {
                return AuthorizationResult.Content(new Dictionary<string, object> {
                    ["keys"] = Array.Empty<object>(),
                });
            }

            foreach (var row in encryptionRows) {
                if (row.Kind != SecurityConstants.Kinds.PrivateKey
                    || SecurityKeyAdapter.ToEncryptionAlgorithm(row.Algorithm) is not { } algorithm
                    || row.ToInlineKeyMaterial() is not { } material) {
                    continue;
                }

                loaded.Add(material);
                if (RequestObjectDecrypter<TSecurity>.CreateDecryptionKey(material, algorithm) is not null) {
                    materials.Add((material, JsonWebKeyUseNames.Enc));
                }
            }

            var entries = new List<JwkEntry>(materials.Count);
            foreach (var (material, use) in materials) {
                var jwk = SecurityKeyAdapter.ToJsonWebKeySet([material]).Keys.FirstOrDefault()
                          ?? throw new NotSupportedException(
                              string.Format(AuthorizationResources.GetResourceString(AuthorizationResources.NOT_SUPPORTED), material.Security.Kind));

                var alg = use == JsonWebKeyUseNames.Enc
                    ? SecurityKeyAdapter.ToEncryptionAlgorithm(material.Security.Algorithm)
                    : SecurityKeyAdapter.ToSigningAlgorithm(material.Security.Algorithm);

                entries.Add(new() {
                    Kty = jwk.Kty,
                    Use = use,
                    Alg = alg,
                    Kid = material.Security.Kid ?? jwk.Kid,
                    N   = jwk.N,
                    E   = jwk.E,
                    Crv = jwk.Crv,
                    X   = jwk.X,
                    Y   = jwk.Y,
                });
            }

            return AuthorizationResult.Content(new Dictionary<string, object> {
                ["keys"] = entries,
            });
        } finally {
            foreach (var material in loaded) {
                material.Dispose();
            }
        }
    }

    private async Task<List<TSecurity>> CollectPublishedRowsAsync(
        string            parent,
        string            usage,
        DateTimeOffset    now,
        CancellationToken ct
    ) {
        var rows = new List<TSecurity>();
        await foreach (var row in securities.ListByParentAsync(parent, null, usage, null, ct)) {
            if (row.Status == SecurityConstants.Statuses.Valid
             || usage == SecurityConstants.Usages.Signing && row.Status == SecurityConstants.Statuses.Staged
             || SecurityKeyLifecycle.IsRetained(row, now, security.Value.RetiredKeyRetention)) {
                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>
    ///     Wire DTO for a single JWKS entry. <see cref="JsonPropertyNameAttribute" /> pins the
    ///     RFC 7517 member names against any configured naming policy, and the
    ///     <see cref="JsonIgnoreAttribute" /> conditions pin member presence: metadata members
    ///     always serialize (nulls included), while key-material members serialize only when
    ///     populated.
    /// </summary>
    private sealed class JwkEntry
    {
        [JsonPropertyName(JsonWebKeyParameterNames.Kty)]
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public string? Kty { get; set; }

        [JsonPropertyName(JsonWebKeyParameterNames.Use)]
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public string? Use { get; set; }

        [JsonPropertyName(JsonWebKeyParameterNames.Alg)]
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public string? Alg { get; set; }

        [JsonPropertyName(JsonWebKeyParameterNames.Kid)]
        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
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
