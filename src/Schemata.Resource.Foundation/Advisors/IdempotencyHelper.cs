using System;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Caching.Skeleton;
using Schemata.Core.Building;
using Schemata.Dispatch;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Shared cache, caller, and payload helpers for request idempotency advisors.
/// </summary>
internal static class IdempotencyHelper
{
    private const string IssuerClaimType = "iss";

    private static readonly DefaultJsonTypeInfoResolver PayloadResolver = new() {
        Modifiers = {
            static info => {
                var identified = typeof(IRequestIdentification).IsAssignableFrom(info.Type);
                for (var i = info.Properties.Count - 1; i >= 0; i--) {
                    var property = info.Properties[i];
                    if (RequestContract.IsPrincipalMember(info.Type, property.AttributeProvider)) {
                        info.Properties.RemoveAt(i);
                    } else if (identified
                            && property.AttributeProvider is PropertyInfo { Name: nameof(IRequestIdentification.RequestId) }
                            && property.Get is { } get) {
                        property.Get = value => get(value) is string id ? CanonicalRequestId(id) : null;
                    }
                }
            },
        },
    };
    private static readonly JsonSerializerOptions PayloadJson = new() { TypeInfoResolver = PayloadResolver };

    internal static string ValidateRequestId(string id) {
        if (id.Length > 36 || id.AsSpan().IndexOfAnyExceptInRange(' ', '~') >= 0) {
            throw new ValidationException([new() {
                Field = "request_id",
                Reason = ErrorReasons.InvalidRequestId,
                Description = "The request_id must contain at most 36 printable ASCII characters.",
            }]);
        }
        return CanonicalRequestId(id);
    }

    private static string CanonicalRequestId(string id) =>
        id.Length == 36 && Guid.TryParseExact(id, "D", out var uuid) ? uuid.ToString("D") : id;

    /// <summary>Resolves the resource options from the advisor pipeline's service provider, falling back to defaults.</summary>
    public static SchemataResourceOptions ResolveOptions(IServiceProvider sp) {
        return sp.GetService<IOptions<SchemataResourceOptions>>()?.Value ?? new SchemataResourceOptions();
    }

    /// <summary>
    ///     Reads the cache entry under <paramref name="key" /> and, when it is a finalized
    ///     (DONE) envelope, returns its payload. A payload-hash mismatch raises a
    ///     <see cref="ValidationException" /> on <c>request_id</c> (same request id, different
    ///     payload). A missing entry or a still-pending reservation yields <c>(false, null)</c>.
    /// </summary>
    public static async Task<(bool Found, TPayload? Payload)> ReadDoneAsync<TPayload>(
        ICacheProvider    cache,
        string            key,
        string            payloadHash,
        CancellationToken ct
    )
        where TPayload : class {
        var bytes = await cache.GetAsync(key, ct);
        if (bytes is null) {
            return (false, null);
        }

        if (JsonSerializer.Deserialize<IdempotencyHeader>(bytes) is not { Kind: IdempotencyKind.Done } header) {
            return (false, null);
        }

        EnsurePayloadMatches(header.Hash, payloadHash);
        var cached = JsonSerializer.Deserialize<IdempotencyEnvelope<TPayload>>(bytes);
        return (cached is not null, cached?.Payload);
    }

    /// <summary>
    ///     Throws <see cref="ValidationException" /> when the reservation under <paramref name="key" />
    ///     is still pending and was made with a different payload: the <c>request_id</c> is being
    ///     reused, so the replay is rejected without waiting for the in-flight attempt to finalize.
    /// </summary>
    public static async Task ThrowIfPendingMismatchAsync(
        ICacheProvider    cache,
        string            key,
        string            payloadHash,
        CancellationToken ct
    ) {
        var bytes = await cache.GetAsync(key, ct);
        if (bytes is not null && JsonSerializer.Deserialize<IdempotencyHeader>(bytes) is { Kind: IdempotencyKind.Pending } header) {
            EnsurePayloadMatches(header.PayloadHash, payloadHash);
        }
    }

    internal static async Task ValidatePreviewAsync<TRequest>(ICacheProvider cache, string key, TRequest request, CancellationToken ct) {
        var bytes = await cache.GetAsync(key, ct);
        if (bytes is null) {
            return;
        }

        var header = JsonSerializer.Deserialize<IdempotencyHeader>(bytes);
        if (header is { Kind: IdempotencyKind.Done or IdempotencyKind.Pending }) {
            var hash = header.Kind == IdempotencyKind.Done ? header.Hash : header.PayloadHash;
            EnsurePayloadMatches(hash, HashPayload(request, PreviewPayload<TRequest>.Contract));
        }
    }

    private static void EnsurePayloadMatches(string? cached, string expected) {
        if (cached != expected) {
            throw new ValidationException([
                new() {
                    Field       = "request_id",
                    Reason      = ErrorReasons.RequestIdPayloadMismatch,
                    Description = "The request_id was already used with a different request payload.",
                },
            ]);
        }
    }

    /// <summary>
    ///     Derives a stable caller identifier partitioning the idempotency cache
    ///     per <seealso href="https://google.aip.dev/155">AIP-155: Request identification</seealso>:
    ///     a cached result is only replayed to the caller that produced it.
    /// </summary>
    public static string PrincipalId(ClaimsPrincipal? principal) {
        if (principal?.Identity is not ClaimsIdentity { IsAuthenticated: true } identity) {
            return Principals.Anonymous;
        }

        var subject = identity.FindFirst(IdentityClaims.Subject)
                   ?? identity.FindFirst(ClaimTypes.NameIdentifier)
                   ?? identity.FindFirst(identity.NameClaimType);
        if (subject is null || string.IsNullOrWhiteSpace(subject.Value)) {
            throw new UnauthenticatedException();
        }

        var issuer = subject.Issuer == ClaimsIdentity.DefaultIssuer
            ? identity.FindFirst(IssuerClaimType)?.Value
            : subject.Issuer;
        return JsonSerializer.Serialize(new[] { issuer, subject.Value, issuer is null ? identity.AuthenticationType : null });
    }

    /// <summary>
    ///     Hashes the canonical JSON of the request so a replayed
    ///     <c>request_id</c> with a different payload is rejected instead of
    ///     served another request's cached result.
    /// </summary>
    public static string HashPayload<TRequest>(TRequest request, JsonTypeInfo? contract = null) {
        var json = contract is null
            ? JsonSerializer.SerializeToUtf8Bytes(request, PayloadJson)
            : JsonSerializer.SerializeToUtf8Bytes(request, contract);
        return Convert.ToHexString(SHA256.HashData(json));
    }

    private static class PreviewPayload<TRequest>
    {
        internal static readonly JsonTypeInfo Contract = CreateContract();

        private static JsonTypeInfo CreateContract() {
            var type = typeof(TRequest);
            // Separate root metadata leaves the request, nested properties and live fingerprints unchanged.
            var contract = PayloadResolver.GetTypeInfo(type, PayloadJson);
            if (!typeof(IValidation).IsAssignableFrom(type)) {
                return contract;
            }

            var getter = typeof(IValidation).GetProperty(nameof(IValidation.ValidateOnly))?.GetMethod;
            if (!type.IsInterface) {
                var map = type.GetInterfaceMap(typeof(IValidation));
                getter = map.TargetMethods[Array.IndexOf(map.InterfaceMethods, getter)];
            }

            foreach (var property in contract.Properties) {
                if (property.Get is not null
                 && property.AttributeProvider is PropertyInfo { GetMethod: { } method }
                 && method.GetBaseDefinition() == getter?.GetBaseDefinition()) {
                    object liveValue = false;
                    property.Get = _ => liveValue;
                    break;
                }
            }

            return contract;
        }
    }
}
