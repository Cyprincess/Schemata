using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Authorization.Skeleton.Errors;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Dispatch;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation;

/// <summary>
///     Allowlisted remote failure codec for <see cref="OAuthException" />.
///     Projects resx resource keys and metadata from <see cref="ErrorInfoDetail" />, or
///     sanitized application-authorized descriptions produced via
///     <see cref="OAuthException.FromDescription" />, alongside allowlisted protocol headers
///     (<c>WWW-Authenticate</c>, <c>DPoP-Nonce</c>), callback routing facts, and authorized
///     browser session operations.
/// </summary>
internal sealed class OAuthFailureCodec : IRequestFailureCodec
{
    public RequestFailure? Encode(Exception error) {
        if (error is not OAuthException oauth) {
            return null;
        }

        var rendered = oauth.CreateErrorResponse() as OAuthErrorResponse;
        var publicError = new SchemataException(oauth.Code, oauth.Status) { Details = rendered?.Details ?? oauth.Details };
        var payload = new WireOAuthFailure(
            Kind: Contracts.OAuthFailure,
            Error: PublicRequestFailure.Encode(publicError),
            ResourceKey: oauth.ResourceKey,
            Description: oauth.ResourceKey is null ? rendered?.ErrorDescription : null,
            RedirectUri: oauth.RedirectUri,
            ResponseMode: oauth.ResponseMode,
            State: oauth.State,
            SessionState: oauth.SessionState,
            ErrorUri: oauth.ErrorUri,
            OmitErrorParameters: oauth.OmitErrorParameters,
            Headers: FilterAllowedHeaders(oauth.Headers),
            BrowserOperations: oauth.BrowserOperations.Count == 0 ? null : oauth.BrowserOperations);

        return new RequestFailure(
            RequestFailureKinds.Domain,
            oauth.Code,
            oauth.Status,
            JsonSerializer.SerializeToElement(payload, AuthorizationWireJson.Options));
    }

    public Exception? Decode(RequestFailure failure) {
        if (!string.Equals(failure.Kind, RequestFailureKinds.Domain, StringComparison.Ordinal)
         || failure.Details.ValueKind != JsonValueKind.Object
         || !failure.Details.TryGetProperty("kind", out var kind)
         || kind.ValueKind != JsonValueKind.String
         || kind.GetString() != Contracts.OAuthFailure) {
            return null;
        }

        WireOAuthFailure? payload;
        try {
            payload = failure.Details.Deserialize<WireOAuthFailure>(AuthorizationWireJson.Options);
        } catch (JsonException) {
            return null;
        }

        if (payload?.Error is not { Status: { Length: > 0 } status } projected
         || projected.Code != failure.Code || status != failure.Status
         || payload.BrowserOperations?.Any(op => op is null || !Enum.IsDefined(op.Kind)) == true
         || PublicRequestFailure.Decode(projected) is not { } facts) {
            return null;
        }

        var metadata = facts.Details?.OfType<ErrorInfoDetail>().FirstOrDefault()?.Metadata
                           ?.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal);
        var error = payload.ResourceKey is { Length: > 0 } key
            ? new OAuthException(status, key, metadata, projected.Code)
            : OAuthException.FromDescription(status, payload.Description ?? string.Empty, projected.Code);
        error.Details = facts.Details;
        error.RedirectUri         = payload.RedirectUri;
        error.ResponseMode        = payload.ResponseMode;
        error.State               = payload.State;
        error.ErrorUri            = payload.ErrorUri;
        error.OmitErrorParameters = payload.OmitErrorParameters;
        error.Headers             = FilterAllowedHeaders(payload.Headers);

        return error.WithBrowserOutcome(payload.BrowserOperations ?? [], payload.SessionState);
    }

    private static Dictionary<string, string>? FilterAllowedHeaders(IDictionary<string, string>? headers) {
        if (headers is not { Count: > 0 }) {
            return null;
        }

        Dictionary<string, string>? allowed = null;
        foreach (var (key, value) in headers) {
            if (string.IsNullOrEmpty(value)) {
                continue;
            }

            if (string.Equals(key, Headers.WwwAuthenticate, StringComparison.OrdinalIgnoreCase)) {
                allowed ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                allowed[Headers.WwwAuthenticate] = value;
            } else if (string.Equals(key, Headers.DpopNonce, StringComparison.OrdinalIgnoreCase)) {
                allowed ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                allowed[Headers.DpopNonce] = value;
            }
        }

        return allowed;
    }

    private sealed record WireOAuthFailure(
        string                                  Kind,
        RequestFailure                          Error,
        string?                                 ResourceKey,
        string?                                 Description,
        string?                                 RedirectUri,
        string?                                 ResponseMode,
        string?                                 State,
        string?                                 SessionState,
        string?                                 ErrorUri,
        bool                                    OmitErrorParameters,
        Dictionary<string, string>?             Headers,
        IReadOnlyList<BrowserSessionOperation>? BrowserOperations
    );
}
