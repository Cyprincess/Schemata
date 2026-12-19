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
using Schemata.Core.Building;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Caching.Skeleton;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Resource.Foundation.Advisors;

/// <summary>
///     Shared cache, caller, and payload helpers for request idempotency advisors.
/// </summary>
internal static class IdempotencyHelper
{
    private const string IssuerClaimType = "iss";

    private static readonly JsonSerializerOptions PayloadJson = new() {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver {
            Modifiers = {
                static info => {
                    if (!typeof(IRequestIdentification).IsAssignableFrom(info.Type)) return;
                    foreach (var property in info.Properties) {
                        if (property.AttributeProvider is PropertyInfo { Name: nameof(IRequestIdentification.RequestId) }
                         && property.Get is { } get) {
                            property.Get = value => get(value) is string id ? CanonicalRequestId(id) : null;
                        }
                    }
                },
            },
        },
    };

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

        if (JsonSerializer.Deserialize<IdempotencyHeader>(bytes)?.Kind != IdempotencyKind.Done) {
            return (false, null);
        }

        var cached = JsonSerializer.Deserialize<IdempotencyEnvelope<TPayload>>(bytes);
        if (cached is null) {
            return (false, null);
        }

        if (cached.Hash != payloadHash) {
            throw PayloadMismatch();
        }

        return (true, cached.Payload);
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
        if (bytes is null
            || JsonSerializer.Deserialize<IdempotencyHeader>(bytes)?.Kind != IdempotencyKind.Pending) {
            return;
        }

        if (JsonSerializer.Deserialize<PendingIdempotencyRecord>(bytes)?.PayloadHash != payloadHash) {
            throw PayloadMismatch();
        }
    }

    private static ValidationException PayloadMismatch() {
        return new([
            new() {
                Field       = "request_id",
                Reason      = ErrorReasons.RequestIdPayloadMismatch,
                Description = "The request_id was already used with a different request payload.",
            },
        ]);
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
    public static string HashPayload<TRequest>(TRequest request) {
        var json = JsonSerializer.SerializeToUtf8Bytes(request, PayloadJson);
        return Convert.ToHexString(SHA256.HashData(json));
    }
}
