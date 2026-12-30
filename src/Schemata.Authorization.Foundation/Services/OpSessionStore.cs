using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Common;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>
///     Cookie-backed browser mirror for the OP session identifier, per
///     <seealso href="https://openid.net/specs/openid-connect-session-1_0.html#OPRequest">
///         OpenID Connect Session Management 1.0 §3.2: OP Request
///     </seealso>
///     : the sid lives in an HttpOnly <c>{opstate}.sid</c> cookie bound to the subject it was
///     persisted for, memoized per request so repeated issuance within one request observes one
///     identifier without cookie churn. The mirror is untrusted evidence — it never overrides a
///     verified host ticket, and the subject binding keeps an account switch (A to B) from
///     reusing the previous account's session. Clearing the canonical target deletes the cookie
///     and rotates the OP user-agent state. Both cookies are named through the executing
///     request scope's <see cref="BrowserCookieNames" />, so read, write, and delete address
///     the one physical name the state profile owns.
/// </summary>
internal sealed class OpSessionStore(
    IHttpContextAccessor               accessor,
    IOptions<SessionManagementOptions> session
) : IOpSessionStore
{
    /// <summary>Runs after host-ticket adapters so sign-out precedes browser-state rotation.</summary>
    public const int DefaultOrder = 100;

    private static readonly object SidKey = new();

    private string OpStateCookie {
        get {
            var http = accessor.HttpContext ?? throw new InvalidOperationException("The OP session store requires an executing request.");
            return Names(http).Get(session.Value.OpStateCookieName);
        }
    }

    private string SidCookie {
        get {
            var http = accessor.HttpContext ?? throw new InvalidOperationException("The OP session store requires an executing request.");
            return Names(http).Get(session.Value.OpStateCookieName + ".sid");
        }
    }

    private static BrowserCookieNames Names(HttpContext http) {
        return http.RequestServices.GetRequiredService<BrowserCookieNames>();
    }

    #region IOpSessionStore Members

    public int Order => DefaultOrder;

    public Task<OpSessionEvidence?> ReadAsync(ClaimsPrincipal? principal, string? subject, CancellationToken ct = default, IBrowserSessionContext? browser = null) {
        var (sid, bound) = browser is not null
            ? browser.Mirror?.Read() ?? default
            : ReadMirror();
        return Task.FromResult(sid is { Length: > 0 }
            ? new OpSessionEvidence(bound, sid, OpSessionProvenance.BrowserMirror)
            : null);
    }

    public Task<LogoutSessionEvidence?> ReadLogoutAsync(
        LogoutSessionTarget target, ClaimsPrincipal? principal, CancellationToken ct = default, IBrowserSessionContext? browser = null) {
        return Task.FromResult<LogoutSessionEvidence?>(null);
    }

    public Task PersistAsync(string sessionId, ClaimsPrincipal? principal, string? subject, CancellationToken ct = default, IBrowserSessionContext? browser = null) {
        if (browser is not null) {
            browser.Mirror?.Persist(sessionId, subject);
            return Task.CompletedTask;
        }

        var http = accessor.HttpContext;
        if (http is null) {
            return Task.CompletedTask;
        }

        var (storedSid, storedSubject) = ReadMirror();
        if (!string.Equals(storedSid, sessionId, StringComparison.Ordinal)
         || !string.Equals(storedSubject, subject, StringComparison.Ordinal)) {
            WriteMirrorCookie(http, SidCookie, sessionId, subject);
            OpState.Rotate(http, OpStateCookie);
        } else {
            OpState.GetOrCreate(http, OpStateCookie);
        }

        Memoize(http, sessionId, subject);

        return Task.CompletedTask;
    }

    public Task ClearAsync(string? sessionId, ClaimsPrincipal? principal, string? subject, CancellationToken ct = default, IBrowserSessionContext? browser = null) {
        if (browser is not null) {
            browser.Mirror?.Clear(sessionId, subject);
            return Task.CompletedTask;
        }

        var http = accessor.HttpContext;
        if (http is null) return Task.CompletedTask;
        var (storedSid, storedSubject) = ReadMirror();
        if (!string.IsNullOrWhiteSpace(storedSid) && !string.IsNullOrWhiteSpace(sessionId)
            && !string.Equals(storedSid, sessionId, StringComparison.Ordinal)
         || !string.IsNullOrWhiteSpace(storedSubject) && !string.IsNullOrWhiteSpace(subject)
            && !string.Equals(storedSubject, subject, StringComparison.Ordinal)) {
            return Task.CompletedTask;
        }

        DeleteMirrorCookie(http, SidCookie);
        OpState.Rotate(http, OpStateCookie);

        // Record the cleared state in the request-local mirror so a later Read in this same
        // request falls back to neither the memo nor the stale incoming cookie, and a later
        // Persist observes a change and writes a fresh cookie.
        Memoize(http, string.Empty, null);

        return Task.CompletedTask;
    }

    #endregion

    internal static void Memoize(HttpContext http, string sid, string? subject) {
        http.Items[SidKey] = new Memoized(sid, subject);
    }

    internal static void WriteMirrorCookie(HttpContext http, string sidCookie, string sid, string? subject) {
        var raw = $"{sid}|{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(subject ?? string.Empty))}";
        http.Response.Cookies.Append(sidCookie, raw, new() {
            Secure   = true,
            SameSite = SameSiteMode.None,
            HttpOnly = true,
            Path     = "/",
        });
    }

    internal static void DeleteMirrorCookie(HttpContext http, string sidCookie) {
        // Delete removes matching Set-Cookie headers already queued for this response.
        http.Response.Cookies.Append(sidCookie, string.Empty, new() {
            Expires  = DateTimeOffset.UnixEpoch,
            Secure   = true,
            SameSite = SameSiteMode.None,
            HttpOnly = true,
            Path     = "/",
        });
    }

    internal static (string? Sid, string? Subject) DecodeMirror(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) {
            return (null, null);
        }

        var separator = raw.IndexOf('|');
        if (separator <= 0) {
            return (null, null);
        }

        var sid = raw[..separator];
        string? subject;
        try {
            subject = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(raw[(separator + 1)..]));
        } catch (FormatException) {
            return (null, null);
        }

        return string.IsNullOrEmpty(subject) ? (sid, null) : (sid, subject);
    }

    private (string? Sid, string? Subject) ReadMirror() {
        var http = accessor.HttpContext;
        if (http is null) {
            return (null, null);
        }

        if (http.Items.TryGetValue(SidKey, out var current) && current is Memoized memo) {
            return (memo.Sid, memo.Subject);
        }

        var raw = http.Request.Cookies[SidCookie];
        return DecodeMirror(raw);
    }

    private sealed record Memoized(string Sid, string? Subject);
}
