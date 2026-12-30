using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Common;

namespace Schemata.Authorization.Foundation;

/// <summary>
///     Reads verified host-ticket evidence and performs host application-scheme sign-out on the
///     originating HTTP host.
/// </summary>
public interface IHostTicketEvidenceProvider
{
    /// <summary>Authenticates the configured application scheme on <paramref name="http" /> and projects minimal evidence.</summary>
    Task<HostTicketEvidence?> ReadAsync(HttpContext http, CancellationToken ct = default);

    /// <summary>Rechecks the live application ticket on <paramref name="http" /> and signs out only if it owns the authorized target.</summary>
    Task ClearAsync(HttpContext http, string? sessionId, string? subject, CancellationToken ct = default);
}

internal static class BrowserSessionHost
{
    public static BrowserSession ReadFrom(HttpContext http) {
        if (GetCookieOptions(http) is not ({ } names, { } name)) {
            return new BrowserSession(null);
        }

        var (sid, subject) = OpSessionStore.DecodeMirror(http.Request.Cookies[names.Get(name + ".sid")]);
        var state = ReadCookieState(http, names.Get(name));
        return new BrowserSession(new BrowserMirrorEvidence(sid, subject, state));
    }

    public static string? ReadState(HttpContext http) =>
        GetCookieOptions(http) is ({ } names, { } name)
            ? ReadCookieState(http, names.Get(name)) ?? string.Empty
            : null;

    private static string? ReadCookieState(HttpContext http, string name) {
        var state = http.Request.Cookies[name];
        return string.IsNullOrWhiteSpace(state) ? null : state;
    }

    private static (BrowserCookieNames?, string?) GetCookieOptions(HttpContext http) {
        var services = http.RequestServices;
        return services?.GetService<SessionStateFormulator>() is not null
            && services.GetService<BrowserCookieNames>() is { } names
            && services.GetService<IOptions<SessionManagementOptions>>()?.Value is { } options
            && !string.IsNullOrWhiteSpace(options.OpStateCookieName)
            ? (names, options.OpStateCookieName)
            : default;
    }

    public static Task<HostTicketEvidence?> ReadHostTicketAsync(HttpContext http, CancellationToken ct) {
        return http.RequestServices?.GetService<IHostTicketEvidenceProvider>() is { } provider
            ? provider.ReadAsync(http, ct)
            : Task.FromResult<HostTicketEvidence?>(null);
    }

    public static async Task<AuthorizationResult> ExecuteWithBrowserAsync(
        BrowserSession?                                                             browser,
        HostTicketEvidence?                                                         hostTicket,
        Func<IBrowserSessionContext?, CancellationToken, Task<AuthorizationResult>> work,
        CancellationToken                                                           ct
    ) {
        var execution = browser is not null || hostTicket is not null
            ? new BrowserSessionExecution(browser, hostTicket)
            : null;
        if (execution is null) {
            return await work(null, ct);
        }

        try {
            var result = await work(execution, ct);
            return result.WithBrowserOutcome(Merge(execution.Operations, result.BrowserOperations), result.SessionState);
        } catch (OAuthException error) {
            throw error.WithBrowserOutcome(Merge(execution.Operations, error.BrowserOperations), error.SessionState);
        }
    }

    private static IReadOnlyList<BrowserSessionOperation> Merge(
        IReadOnlyList<BrowserSessionOperation> collected,
        IReadOnlyList<BrowserSessionOperation> explicitOperations
    ) {
        if (collected.Count == 0) return explicitOperations;

        // A result can carry a copy of the collected prefix. Only the same operation instances
        // identify that source; two independently issued operations may have equal values.
        var prefix = 0;
        while (prefix < collected.Count && prefix < explicitOperations.Count
            && ReferenceEquals(collected[prefix], explicitOperations[prefix])) {
            prefix++;
        }

        if (prefix == explicitOperations.Count) return collected;

        var merged = new BrowserSessionOperation[collected.Count + explicitOperations.Count - prefix];
        for (var i = 0; i < collected.Count; i++) merged[i] = collected[i];
        for (var i = prefix; i < explicitOperations.Count; i++) {
            merged[collected.Count + i - prefix] = explicitOperations[i];
        }
        return merged;
    }

    public static async Task ApplyAsync(IReadOnlyList<BrowserSessionOperation> operations, HttpContext http, CancellationToken ct) {
        foreach (var operation in operations) {
            if (operation.Kind == BrowserSessionOperationKind.Clear && operation.ClearHostTicket) {
                if (http.RequestServices.GetService<IHostTicketEvidenceProvider>() is { } provider) {
                    await provider.ClearAsync(http, operation.SessionId, operation.Subject, ct);
                }
            } else {
                ApplyCookieOperation(operation, http);
            }
        }
    }

    private static void ApplyCookieOperation(BrowserSessionOperation operation, HttpContext http) {
        if (GetCookieOptions(http) is not ({ } names, { } name)) {
            return;
        }

        var opStateCookie = names.Get(name);
        var sidCookie     = names.Get(name + ".sid");

        switch (operation.Kind) {
            case BrowserSessionOperationKind.Persist:
                if (!string.IsNullOrWhiteSpace(operation.SessionId)) {
                    OpSessionStore.WriteMirrorCookie(http, sidCookie, operation.SessionId, operation.Subject);
                    OpSessionStore.Memoize(http, operation.SessionId, operation.Subject);
                }

                if (!string.IsNullOrWhiteSpace(operation.State)) {
                    OpState.WriteAndMemoize(http, opStateCookie, operation.State);
                }

                break;

            case BrowserSessionOperationKind.Clear:
                OpSessionStore.DeleteMirrorCookie(http, sidCookie);
                OpSessionStore.Memoize(http, string.Empty, null);

                if (!string.IsNullOrWhiteSpace(operation.State)) {
                    OpState.WriteAndMemoize(http, opStateCookie, operation.State);
                }

                break;

            case BrowserSessionOperationKind.SetState:
                if (!string.IsNullOrWhiteSpace(operation.State)) {
                    OpState.WriteAndMemoize(http, opStateCookie, operation.State);
                }

                break;
        }
    }
}

internal sealed class BrowserSessionExecution : IBrowserSessionContext
{
    private List<BrowserSessionOperation>? _operations;

    public BrowserSessionExecution(BrowserSession? browser, HostTicketEvidence? hostTicket) {
        HostTicket = hostTicket;
        Mirror = browser?.Mirror is { } evidence ? new MirrorExecution(this, evidence) : null;
    }

    public HostTicketEvidence? HostTicket { get; }

    public IBrowserSessionMirror? Mirror { get; }

    public IReadOnlyList<BrowserSessionOperation> Operations => _operations is { } operations ? operations : [];

    public void RecordClearHostTicket(string? sessionId, string? subject) {
        Record(new BrowserSessionOperation(BrowserSessionOperationKind.Clear,
            SessionId: sessionId, Subject: subject, ClearHostTicket: true));
    }

    private void Record(BrowserSessionOperation operation) => (_operations ??= []).Add(operation);

    private sealed class MirrorExecution(BrowserSessionExecution owner, BrowserMirrorEvidence evidence) : IBrowserSessionMirror
    {
        private string? _sid     = evidence.SessionId;
        private string? _subject = evidence.Subject;
        private string? _state   = evidence.State;

        public (string? Sid, string? Subject) Read() => (_sid, _subject);

        public string GetOrCreateState() {
            if (!string.IsNullOrWhiteSpace(_state)) {
                return _state;
            }

            _state = OpState.Mint();
            owner.Record(new BrowserSessionOperation(BrowserSessionOperationKind.SetState, State: _state));
            return _state;
        }

        public void Persist(string sessionId, string? subject) {
            if (string.Equals(_sid, sessionId, StringComparison.Ordinal)
             && string.Equals(_subject, subject, StringComparison.Ordinal)) {
                _ = GetOrCreateState();
                return;
            }

            _sid     = sessionId;
            _subject = subject;
            _state   = OpState.Mint();
            owner.Record(new BrowserSessionOperation(BrowserSessionOperationKind.Persist,
                SessionId: sessionId, Subject: subject, State: _state));
        }

        public void Clear(string? sessionId, string? subject) {
            if ((!string.IsNullOrWhiteSpace(_sid) && !string.IsNullOrWhiteSpace(sessionId)
                 && !string.Equals(_sid, sessionId, StringComparison.Ordinal))
             || (!string.IsNullOrWhiteSpace(_subject) && !string.IsNullOrWhiteSpace(subject)
                 && !string.Equals(_subject, subject, StringComparison.Ordinal))) {
                return;
            }

            _sid     = string.Empty;
            _subject = null;
            _state   = OpState.Mint();
            owner.Record(new BrowserSessionOperation(BrowserSessionOperationKind.Clear,
                SessionId: sessionId, Subject: subject, State: _state));
        }
    }
}
