using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Schemata.Authorization.Skeleton.Services;

namespace Schemata.Authorization.Skeleton;

/// <summary>
///     Result from an authorization endpoint handler.
///     The <see cref="Status" /> property determines how the caller should proceed.
/// </summary>
/// <remarks>
///     <see cref="SignIn" /> is the success path — the pipeline continues.
///     <see cref="Redirect" /> and <see cref="Content" /> are final for the HTTP layer.
///     <see cref="Challenge" /> means client authentication failed.
/// </remarks>
public sealed class AuthorizationResult
{
    private AuthorizationResult(
        AuthorizationStatus          status,
        ClaimsPrincipal?             principal,
        Dictionary<string, string?>? properties
    ) {
        Status     = status;
        Principal  = principal;
        Properties = properties;
    }

    /// <summary>Outcome that drives downstream handling.</summary>
    public AuthorizationStatus Status { get; }

    /// <summary>Authenticated principal for <see cref="AuthorizationStatus.SignIn" /> results.</summary>
    public ClaimsPrincipal? Principal { get; }

    /// <summary>
    ///     Forwarded to the caller alongside <see cref="SignIn" /> so the outer HTTP handler can
    ///     attach them to the callback redirect query string.
    /// </summary>
    public Dictionary<string, string?>? Properties { get; }

    /// <summary>Redirect target for <see cref="AuthorizationStatus.Redirect" /> results.</summary>
    public string? RedirectUri { get; set; }

    /// <summary>Response payload for <see cref="AuthorizationStatus.Content" /> and <see cref="AuthorizationStatus.Challenge" /> results.</summary>
    public object? Data { get; set; }

    /// <summary>Ordered session effects for the originating HTTP host.</summary>
    public IReadOnlyList<BrowserSessionOperation> BrowserOperations { get; private init; } = [];

    /// <summary>Session state computed during authorization.</summary>
    public string? SessionState { get; private init; }

    public AuthorizationResult WithBrowserOutcome(IReadOnlyList<BrowserSessionOperation> operations, string? sessionState) =>
        new(Status, Principal, Properties) {
            Data = Data,
            RedirectUri = RedirectUri,
            BrowserOperations = operations.Count == 0 ? [] : Array.AsReadOnly(operations.ToArray()),
            SessionState = sessionState,
        };

    /// <summary>Creates a result indicating the principal is authenticated.</summary>
    public static AuthorizationResult SignIn(ClaimsPrincipal principal, Dictionary<string, string?>? properties = null) {
        return new(AuthorizationStatus.SignIn, principal, properties);
    }

    /// <summary>Creates a result that redirects the user agent to <paramref name="uri" />.</summary>
    public static AuthorizationResult Redirect(string uri) {
        return new(AuthorizationStatus.Redirect, null, null) { RedirectUri = uri };
    }

    /// <summary>Creates a result that returns <paramref name="data" /> as the HTTP response body.</summary>
    public static AuthorizationResult Content(object? data) {
        return new(AuthorizationStatus.Content, null, null) { Data = data };
    }

    /// <summary>
    ///     Creates a result that instructs the HTTP layer to challenge the client.
    ///     The optional <paramref name="scheme" /> specifies the authentication scheme.
    /// </summary>
    public static AuthorizationResult Challenge(string? scheme = null) {
        return new(AuthorizationStatus.Challenge, null, null) { Data = scheme };
    }
}
