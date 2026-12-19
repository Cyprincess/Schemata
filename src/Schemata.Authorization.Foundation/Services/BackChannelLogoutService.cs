using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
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
///     Without a scheduler, notifications are skipped. This asynchronous profile can redirect the
///     browser after submission and before delivery. Clients that negotiate ID Token encryption
///     require an application notifier that supports encrypted Logout Tokens.
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
/// <typeparam name="TSubjectMapping">The pairwise subject-mapping entity type.</typeparam>
/// <typeparam name="TSecurity">The security entity type.</typeparam>
/// <typeparam name="TToken">The token entity type.</typeparam>
public sealed class BackChannelLogoutService<TApp, TSubjectMapping, TSecurity, TToken>(
    IApplicationManager<TApp> apps,
    ITokenStore<TToken>       tokens,
    IServiceProvider          services
) : ILogoutNotifier
    where TApp : SchemataApplication, new()
    where TSubjectMapping : SchemataSubjectMapping, new()
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken, new()
{
    public async Task<LogoutNotificationSnapshot> PrepareAsync(
        string? subject, string? session, CancellationToken ct = default) {
        if (string.IsNullOrWhiteSpace(subject) && string.IsNullOrWhiteSpace(session)) {
            return new([], []);
        }
        var clients = await LogoutSessionHelper.GetSessionClientsAsync(tokens, subject, session, ct);
        var messages = new List<BackChannelLogoutMessage>();
        await foreach (var app in apps.ListAsync(
                           q => q.Where(a => a.BackChannelLogoutUri != null
                                          && a.CanonicalName != null
                                          && clients.Contains(a.CanonicalName)), ct)) {
            if (app.BackChannelLogoutUri is not { } uri
             || !string.IsNullOrWhiteSpace(app.IdTokenEncryptedResponseAlg)
             || (app.BackChannelLogoutSessionRequired && string.IsNullOrWhiteSpace(session))) {
                continue;
            }

            if (messages.Count == 0 && services.GetService<IScheduler>() is null) {
                break;
            }

            var sub = !string.IsNullOrWhiteSpace(subject)
                   && services.GetService<PairwiseSubjectTranslator<TApp, TSubjectMapping>>() is { } translator
                ? await translator.EnsureMappingAsync(app, subject, ct)
                : subject;
            messages.Add(new(uri, app.ClientId, sub, session,
                TokenService<TSecurity>.ResolveIdTokenSigningAlgorithm(app.IdTokenSignedResponseAlg)));
        }
        return new([], messages);
    }

    public async Task DispatchAsync(LogoutNotificationSnapshot snapshot, CancellationToken ct = default) {
        if (snapshot.BackChannelMessages.Count == 0) return;
        if (services.GetService<IScheduler>() is not { } scheduler) return;

        foreach (var message in snapshot.BackChannelMessages) {
            var execution = await scheduler.TriggerAsync<BackChannelLogoutJob<TSecurity>>(new() {
                Variables = new Dictionary<string, string?> {
                    [BackChannelLogoutService.VariableKeys.Uri]              = message.Uri,
                    [BackChannelLogoutService.VariableKeys.Audience]         = message.Audience,
                    [BackChannelLogoutService.VariableKeys.Subject]          = message.Subject,
                    [BackChannelLogoutService.VariableKeys.SessionId]        = message.SessionId,
                    [BackChannelLogoutService.VariableKeys.SigningAlgorithm] = message.SigningAlgorithm,
                },
            }, ct);
            if (execution.State is ExecutionState.Failed or ExecutionState.Cancelled or ExecutionState.Blocked or ExecutionState.Skipped) {
                throw new OAuthException(OAuthErrors.ServerError, SchemataResources.INTERNAL, code: 500);
            }
        }
    }
}
