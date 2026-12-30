using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Common;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Push.Foundation.Jobs;

/// <summary>Bounds periodic rechecks and retries for a selected verifier.</summary>
public sealed record PushVerificationPolicy(TimeSpan Interval, int MaxFailedChecks, TimeSpan InitialBackoff, TimeSpan MaxBackoff)
{
    /// <summary>Checks that the configured cadence and retry budget are representable.</summary>
    public void Validate() {
        var limit = TimeSpan.FromDays(3650);
        if (Interval <= TimeSpan.Zero || Interval > limit) throw new ArgumentOutOfRangeException(nameof(Interval));
        if (MaxFailedChecks < 0) throw new ArgumentOutOfRangeException(nameof(MaxFailedChecks));
        if (InitialBackoff <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(InitialBackoff));
        if (MaxBackoff < InitialBackoff || MaxBackoff > limit) throw new ArgumentOutOfRangeException(nameof(MaxBackoff));
    }
}

/// <summary>Result of a subscription verification, independent of delivery attempts.</summary>
public enum PushVerificationStatus
{
    /// <summary>Current permission was granted.</summary>
    Verified,
    /// <summary>The remote evidence failed verification, or the binding was retired.</summary>
    Failed,
    /// <summary>The observed revision no longer controls the binding.</summary>
    Stale,
    /// <summary>The check was not eligible to send.</summary>
    Rejected,
    /// <summary>A local failure prevented verification from completing; a follow-up may still be eligible.</summary>
    Deferred,
}

/// <summary>Redacted result of a subscription verification.</summary>
public sealed record PushVerificationResult(PushVerificationStatus Status, string? Reason = null, Guid? Revision = null);

/// <summary>Persisted arguments for a single version- and revision-bound verification.</summary>
public sealed record PushVerificationArgs(PushEndpoint Endpoint, string Owner, Guid VerificationRevision, int FailedChecks);

/// <summary>Redacted output from the completed verification execution.</summary>
public sealed record PushVerificationOutput(PushVerificationStatus Status, string? Reason, string? NextExecution, string? NextScheduleReason);

/// <summary>Durable scheduling acceptance, or the reason no scheduler was available.</summary>
public sealed record PushVerificationSchedule(SchemataJobExecution? Execution, string? Reason);

/// <summary>Schedules verification through the effective registration of the Push job type.</summary>
public sealed class PushVerificationScheduler
{
    /// <summary>Submits a recheck for the given committed verification revision.</summary>
    public async Task<PushVerificationSchedule> ScheduleAsync(PushEndpoint endpoint, Guid revision, int failedChecks,
                                                               DateTimeOffset due, AdviceContext parent, CancellationToken ct = default) {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Version == Guid.Empty || string.IsNullOrWhiteSpace(endpoint.Reference) || string.IsNullOrWhiteSpace(endpoint.Provider)
         || revision == Guid.Empty || failedChecks < 0) throw new ArgumentException("Invalid push verification arguments.", nameof(endpoint));
        ct.ThrowIfCancellationRequested();
        var services = parent.ServiceProvider;
        if (!PushVerification.IsEnabled(services, endpoint.Provider)) {
            throw new InvalidOperationException("Push subscription verification is not enabled.");
        }
        if (services.GetService<IScheduler>() is not { } scheduler) return new(null, "scheduler-not-installed");
        var row = await services.GetRequiredService<ISubscriptionTargets>().FindAsync(endpoint, ct);
        if (row is not { Owner: { } owner }) return new(null, "verification-stale");
        var args = new PushVerificationArgs(endpoint, owner, revision, failedChecks);
        var execution = await scheduler.TriggerAsync<VerifyPushSubscriptionJob>(new JobContext {
            StartTime = due.UtcDateTime,
            ArgsJson = JsonSerializer.Serialize(args, SchemataJson.Default),
        }, parent, ct);
        return new(execution, null);
    }
}

/// <summary>Executes one verification through the provider's protocol verifier, on the first claim only.</summary>
[ScheduledJob(JobKey)]
public sealed class VerifyPushSubscriptionJob : IScheduledJob
{
    /// <summary>Default key; the scheduler may assign an application key to the job type.</summary>
    public const string JobKey = "schemata.push.verify";

    public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        var execution = context.Execution ?? throw new InvalidOperationException("Missing push verification execution.");
        if (execution.State != ExecutionState.Running || execution.Attempt < 1) {
            throw new InvalidOperationException("Missing push verification execution claim.");
        }
        if (execution.Attempt != 1) throw new InvalidOperationException("Push verification outcome is unknown.");
        ct.ThrowIfCancellationRequested();

        PushVerificationArgs? args;
        try {
            args = context.ArgsJson is { } json ? JsonSerializer.Deserialize<PushVerificationArgs>(json, SchemataJson.Default) : null;
        } catch (JsonException) {
            throw new InvalidOperationException("Invalid push verification arguments.");
        }
        if (args is null || !Valid(args)) throw new InvalidOperationException("Invalid push verification arguments.");

        var services = parent.ServiceProvider;
        execution.Output = await services.GetRequiredService<PushBindingStateStore>().ForOwnerAsync(args.Owner, RunAsync);

        async Task<string> RunAsync() {
            var run = await services.GetRequiredService<PushVerification>().RunAsync(args.Endpoint, args.VerificationRevision, ct, args.Owner);
            var result = run.Result;
            PushVerificationSchedule? next = null;
            if (result.Revision is { } revision && services.GetKeyedService<PushVerificationPolicy>(args.Endpoint.Provider) is { } policy) {
                var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
                var scheduler = services.GetRequiredService<PushVerificationScheduler>();
                if (result.Status == PushVerificationStatus.Verified) {
                    next = await scheduler.ScheduleAsync(args.Endpoint, revision, 0, now + policy.Interval, parent, ct);
                } else if (result.Status is PushVerificationStatus.Failed or PushVerificationStatus.Deferred) {
                    if (args.FailedChecks >= policy.MaxFailedChecks - 1) {
                        next = new(null, "recheck-budget-exhausted");
                    } else {
                        var count = args.FailedChecks + 1;
                        var ticks = Math.Min(policy.MaxBackoff.Ticks, policy.InitialBackoff.Ticks * Math.Pow(2, count - 1));
                        var due = now + TimeSpan.FromTicks((long)(ticks * (0.5 + Random.Shared.NextDouble() * 0.5)));
                        if (run.RetryAt is { } floor && floor > due) due = floor;
                        next = await scheduler.ScheduleAsync(args.Endpoint, revision, count, due, parent, ct);
                    }
                }
            }
            return JsonSerializer.Serialize(new PushVerificationOutput(result.Status, result.Reason,
                next?.Execution?.CanonicalName, next?.Reason), SchemataJson.Default);
        }
    }

    internal static bool Valid(PushVerificationArgs args) => args.Endpoint is { } endpoint
        && endpoint.Version != Guid.Empty && !string.IsNullOrWhiteSpace(endpoint.Reference) && !string.IsNullOrWhiteSpace(endpoint.Provider)
        && !string.IsNullOrWhiteSpace(args.Owner) && args.VerificationRevision != Guid.Empty && args.FailedChecks >= 0;
}

internal enum PushVerificationEvidenceKind { Grant, Deny, Retire, Reject, Stale, Defer }

internal sealed record PushVerificationEvidence(PushVerificationEvidenceKind Kind, string? Reason = null, DateTimeOffset? RetryAt = null,
                                                Guid? VerifiedKeyRevision = null,
                                                Func<CancellationToken, ValueTask<PushVerificationEvidence?>>? Recheck = null);

internal sealed record PushBindingVerifier(
    Func<PushEndpoint, SchemataPushSubscription, Func<CancellationToken, ValueTask<bool>>, CancellationToken, ValueTask<PushVerificationEvidence>> ProbeAsync,
    Func<PushEndpoint, string, CancellationToken, ValueTask> OnPausedAsync
);

internal sealed class PushVerification(ISubscriptionTargets subscriptions, PushBindingStateStore states, IServiceProvider services)
{
    public static bool IsEnabled(IServiceProvider services, string provider) =>
        services.GetRequiredService<IServiceProviderIsKeyedService>().IsKeyedService(typeof(PushBindingVerifier), provider);

    public async ValueTask<(PushVerificationResult Result, DateTimeOffset? RetryAt)> RunAsync(
        PushEndpoint endpoint, Guid? expectedRevision, CancellationToken ct, string? requiredOwner = null
    ) {
        if (!IsEnabled(services, endpoint.Provider)) return (new(PushVerificationStatus.Rejected, "verification-not-enabled"), null);
        var revision = Guid.NewGuid();
        SchemataPushSubscription? claimed = null;
        for (var retry = 0; retry < PushBindingStateStore.MaxConflictAttempts; retry++) {
            if (await subscriptions.FindAsync(endpoint, ct) is not { ProtectedBinding: not null } row
             || (requiredOwner is not null && !StringComparer.Ordinal.Equals(row.Owner, requiredOwner))) return Stale();
            var state = states.Read(row);
            if (expectedRevision is { } expected && state.Revision != expected) return Stale();
            if (await states.WriteAsync(row, state with { Revision = revision }, ct)) {
                claimed = row;
                break;
            }
        }
        if (claimed is not { ProtectedBinding: { } material }) return Stale();

        PushBindingState? ReadClaim(SchemataPushSubscription row) =>
            StringComparer.Ordinal.Equals(row.ProtectedBinding, material) && states.Read(row) is { } state && state.Revision == revision
                ? state : null;
        async ValueTask<bool> IsCurrent(CancellationToken token) =>
            await subscriptions.FindAsync(endpoint, token) is { } row && ReadClaim(row) is not null;

        var protocol = services.GetRequiredKeyedService<PushBindingVerifier>(endpoint.Provider);
        var evidence = await protocol.ProbeAsync(endpoint, claimed, IsCurrent, ct);
        if (evidence.Recheck is { } recheck) {
            using var lookup = new CancellationTokenSource(PushBindingStateStore.SettlementTimeout);
            if (await recheck(lookup.Token) is { } invalid) evidence = invalid;
        }
        if (evidence.Kind == PushVerificationEvidenceKind.Stale) return Stale();
        if (evidence.Kind == PushVerificationEvidenceKind.Reject) {
            ct.ThrowIfCancellationRequested();
            return (new(PushVerificationStatus.Rejected, evidence.Reason), null);
        }

        // Conflict rechecks share an earlier deadline so a timed-out lookup leaves time to persist the deferral.
        using var retryLookup = evidence.Recheck is null ? null : new CancellationTokenSource(PushBindingStateStore.SettlementTimeout / 2);
        using var settlement = evidence.Kind == PushVerificationEvidenceKind.Grant
            ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
        settlement.CancelAfter(PushBindingStateStore.SettlementTimeout);
        var token = settlement.Token;
        try {
            for (var retry = 0; retry < PushBindingStateStore.MaxConflictAttempts; retry++) {
                if (await subscriptions.FindAsync(endpoint, token) is not { } current || ReadClaim(current) is not { } before) return Stale();
                if (retry != 0 && retryLookup is not null && evidence.Recheck is { } retryCheck
                 && await retryCheck(retryLookup.Token) is { } invalidated) {
                    if (invalidated.Kind == PushVerificationEvidenceKind.Stale) return Stale();
                    evidence = invalidated;
                }
                if (evidence.Kind == PushVerificationEvidenceKind.Retire) {
                    if (!await subscriptions.RetireAsync(endpoint, current.Timestamp, token)) continue;
                    ct.ThrowIfCancellationRequested();
                    return (new(PushVerificationStatus.Failed, evidence.Reason), null);
                }

                var permission = evidence.Kind switch {
                    PushVerificationEvidenceKind.Grant => PushBindingPermission.Granted,
                    PushVerificationEvidenceKind.Deny when before.Permission == PushBindingPermission.Granted => PushBindingPermission.Paused,
                    _ => before.Permission,
                };
                var after = before with {
                    Revision = Guid.NewGuid(),
                    Permission = permission,
                    VerifiedKeyRevision = evidence.Kind == PushVerificationEvidenceKind.Grant ? evidence.VerifiedKeyRevision : before.VerifiedKeyRevision,
                };
                if (!await states.WriteAsync(current, after, token)) continue;
                if (before.Permission == PushBindingPermission.Granted && permission == PushBindingPermission.Paused && evidence.Reason is { } reason) {
                    await protocol.OnPausedAsync(endpoint, reason, token);
                }
                ct.ThrowIfCancellationRequested();
                var status = evidence.Kind switch {
                    PushVerificationEvidenceKind.Grant => PushVerificationStatus.Verified,
                    PushVerificationEvidenceKind.Defer => PushVerificationStatus.Deferred,
                    _ => PushVerificationStatus.Failed,
                };
                return (new(status, evidence.Reason, after.Revision), evidence.RetryAt);
            }
            return Stale();
        } catch (OperationCanceledException error) when (ct.IsCancellationRequested && error.CancellationToken != ct) {
            throw new OperationCanceledException(error.Message, error, ct);
        }

        (PushVerificationResult, DateTimeOffset?) Stale() {
            ct.ThrowIfCancellationRequested();
            return (new(PushVerificationStatus.Stale, "verification-stale"), null);
        }
    }
}
