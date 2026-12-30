using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>Shared constants for back-channel logout operations.</summary>
public static class BackChannelLogoutService
{
    /// <summary>HTTP timeout for individual back-channel logout requests.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>Logout token validity window, measured from job execution time.</summary>
    internal static readonly TimeSpan LogoutTokenLifetime = TimeSpan.FromMinutes(2);

    /// <summary>
    ///     Defines scheduler variable names consumed by back-channel logout jobs.
    /// </summary>
    internal static class VariableKeys
    {
        /// <summary>Scheduler variable containing the relying party logout URI.</summary>
        public const string Uri = "uri";

        /// <summary>Scheduler variable containing the logout token audience (the relying party's client_id).</summary>
        public const string Audience = "audience";

        /// <summary>Scheduler variable containing the recipient-specific subject identifier.</summary>
        public const string Subject = "subject";

        /// <summary>Scheduler variable containing the OP session identifier.</summary>
        public const string SessionId = "sid";

        /// <summary>Scheduler variable containing the negotiated logout-token signing algorithm.</summary>
        public const string SigningAlgorithm = "signing_algorithm";
    }
}

/// <summary>
///     Queues signed OIDC Back-Channel Logout notifications per
///     <seealso href="https://openid.net/specs/openid-connect-backchannel-1_0.html">OpenID Connect Back-Channel Logout 1.0</seealso>.
///     Discovers session clients from stored participation facts, resolves per-RP subject
///     identifiers (pairwise when the pairwise flow feature is installed), and triggers one
///     <see cref="BackChannelLogoutJob{TSecurity}" /> per relying party through <see cref="IScheduler" />
///     carrying the recipient facts; the job signs the logout token at execution time.
///     Waits for outstanding executions before a validated RP return.
///     Clients that negotiate ID Token encryption require an application notifier that supports
///     encrypted Logout Tokens.
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
/// <typeparam name="TSubjectMapping">The pairwise subject-mapping entity type.</typeparam>
/// <typeparam name="TSecurity">The security entity type.</typeparam>
/// <typeparam name="TToken">The token entity type.</typeparam>
public sealed class BackChannelLogoutService<TApp, TSubjectMapping, TSecurity, TToken>(
    IApplicationManager<TApp> apps,
    ITokenStore<TToken>       tokens,
    IServiceProvider          services,
    TimeProvider?             time = null
) : ILogoutNotifier, IBackChannelLogoutCapability
    where TApp : SchemataApplication, new()
    where TSubjectMapping : SchemataSubjectMapping, new()
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken, new()
{
    private static readonly TimeSpan CompletionTimeout = TimeSpan.FromSeconds(30);

    public ValueTask<BackChannelLogoutSupport> GetSupportAsync(CancellationToken ct = default) {
        var available = services.GetService<IScheduler>() is not null;
        return ValueTask.FromResult(new BackChannelLogoutSupport(available, available));
    }

    public async Task<LogoutNotificationSnapshot> PrepareAsync(
        string? subject, string? session, CancellationToken ct = default) {
        if (string.IsNullOrWhiteSpace(subject) && string.IsNullOrWhiteSpace(session)) {
            return new([], []);
        }

        if (services.GetService<IScheduler>() is null) {
            return new([], []);
        }

        var clients = await LogoutSessionHelper.GetSessionClientsAsync(tokens, subject, session, ct);
        List<(TApp App, string Uri)>? recipients = null;
        await foreach (var app in apps.ListAsync(
                           q => q.Where(a => a.BackChannelLogoutUri != null
                                          && a.CanonicalName != null
                                          && clients.Contains(a.CanonicalName)), ct)) {
            if (app.BackChannelLogoutUri is not { } uri
             || !string.IsNullOrWhiteSpace(app.IdTokenEncryptedResponseAlg)
             || (app.BackChannelLogoutSessionRequired && string.IsNullOrWhiteSpace(session))) {
                continue;
            }

            (recipients ??= []).Add((app, uri));
        }

        if (recipients is null) return new([], []);

        // Pairwise projection may open another query on the same connection as the recipient reader.
        var translator = string.IsNullOrWhiteSpace(subject)
            ? null
            : services.GetService<PairwiseSubjectTranslator<TApp, TSubjectMapping>>();
        var messages = new BackChannelLogoutMessage[recipients.Count];
        for (var i = 0; i < messages.Length; i++) {
            var (app, uri) = recipients[i];
            var sub = translator is not null && subject is not null
                ? await translator.EnsureMappingAsync(app, subject, ct)
                : subject;
            messages[i] = new(uri, app.ClientId, sub, session,
                TokenService<TSecurity>.ResolveIdTokenSigningAlgorithm(app.IdTokenSignedResponseAlg));
        }

        return new([], messages);
    }

    public async Task DispatchAsync(LogoutNotificationSnapshot snapshot, AdviceContext parent, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(parent);
        if (snapshot.BackChannelMessages.Count == 0) return;
        if (parent.ServiceProvider.GetService<IScheduler>() is not { } scheduler) return;

        List<string?>? pending = null;
        foreach (var message in snapshot.BackChannelMessages) {
            var execution = await scheduler.TriggerAsync<BackChannelLogoutJob<TSecurity>>(new() {
                Variables = new Dictionary<string, string?> {
                    [BackChannelLogoutService.VariableKeys.Uri]              = message.Uri,
                    [BackChannelLogoutService.VariableKeys.Audience]         = message.Audience,
                    [BackChannelLogoutService.VariableKeys.Subject]          = message.Subject,
                    [BackChannelLogoutService.VariableKeys.SessionId]        = message.SessionId,
                    [BackChannelLogoutService.VariableKeys.SigningAlgorithm] = message.SigningAlgorithm,
                },
            }, parent, ct);
            if (execution.State.IsTerminal()) {
                if (execution.State != ExecutionState.Succeeded) {
                    throw new OAuthException(OAuthErrors.ServerError, SchemataResources.INTERNAL, code: 500);
                }
            } else if (snapshot.PostLogoutRedirectUri is not null) {
                (pending ??= []).Add(execution.CanonicalName ?? execution.Name);
            }
        }

        if (pending is null) return;

        var operations = parent.ServiceProvider.GetRequiredService<IOperationService>();
        using var timeout = new CancellationTokenSource(CompletionTimeout, time ?? TimeProvider.System);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try {
            foreach (var name in pending) {
                if (string.IsNullOrWhiteSpace(name)) {
                    throw new InvalidOperationException("Back-channel logout execution has no name to observe.");
                }

                var operation = await operations.WaitAsync(name, parent, wait.Token);
                wait.Token.ThrowIfCancellationRequested();
                if (operation is not { Done: true, Error: null, Response: not null }) {
                    throw new InvalidOperationException($"Back-channel logout execution '{name}' did not succeed: "
                        + (operation.Error?.Message ?? "completion is unconfirmed"));
                }
            }
        } catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested) {
            throw new TimeoutException("Back-channel logout did not reach a confirmed outcome before the redirect deadline.", ex);
        }
    }
}
