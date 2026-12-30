using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Advice;
using Schemata.Entity.Repository;
using Schemata.Dispatch;
using Schemata.Scheduling.Foundation.Settlement;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Advisors;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Services;

namespace Schemata.Scheduling.Foundation;

/// <summary>
///     The single executor for every <typeparamref name="TExecution" /> occurrence. The scheduler
///     materializes a <see cref="ExecutionState.Pending" /> row up front (immediate or future-dated)
///     and arms a timer that signals this dispatcher at the row's due time; the dispatcher drains
///     the pending set through <see cref="IJobExecutionStore{TJob,TExecution}" />, claims each row
///     with a <see cref="ExecutionState.Pending" /> → <see cref="ExecutionState.Running" />
///     transition guarded by the concurrency token, runs the advisor / observer / job-body pipeline
///     under a renewed lease, and records the terminal state so the scheduling writer stages the
///     job row and re-arms recurring schedules. Multiple dispatchers can scale execution
///     horizontally; only the row claim serializes them.
/// </summary>
/// <remarks>
///     Lease, retry-ceiling, and crash-recovery semantics are owned here and carried by the
///     <see cref="IJobExecutionStore{TJob,TExecution}" /> contract: a claim holds a lease
///     (<see cref="JobRegistration.Lease" /> falling back to
///     <see cref="SchemataSchedulingOptions.ExecutionLease" />) renewed from claim through
///     setup and termination; when the lease lapses without renewal (host shutdown or crash), the row
///     returns to the pending set and any live dispatcher reclaims it. A job body that fails with
///     attempts remaining is requeued with linear backoff; the attempt that reaches
///     <see cref="JobRegistration.MaxAttempts" /> is settled <see cref="ExecutionState.Failed" />.
/// </remarks>
public sealed class JobExecutionDispatcher<TJob, TExecution>(
    IServiceProvider                                    services,
    ILogger<JobExecutionDispatcher<TJob, TExecution>>?  logger       = null,
    TimeProvider?                                       time = null
) : BackgroundService
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    private const           int           BatchSize = 100;
    private static readonly TimeSpan      Interval  = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan      DefaultLease   = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan      DefaultBackoff = TimeSpan.FromSeconds(30);
    private readonly        SemaphoreSlim _pending  = new(0, 1);
    private                 int           _signaled;
    private readonly        IActiveExecutionRegistry _executions = services.GetRequiredService<IActiveExecutionRegistry>();
    private readonly        TimeProvider  _time     = time ?? TimeProvider.System;


    /// <summary>Wakes the dispatch loop after a producer commits (or a timer arms) a due execution row.</summary>
    public void NotifyPending() {
        if (Interlocked.Exchange(ref _signaled, 1) == 0) {
            _pending.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken st) {
        while (!st.IsCancellationRequested) {
            try {
                await DispatchPendingAsync(st);
            } catch (OperationCanceledException) when (st.IsCancellationRequested) {
                return;
            } catch (Exception ex) {
                logger?.LogError(ex, "Job execution dispatch pass failed; retrying next interval.");
            }
            using var interval = new CancellationTokenSource(Interval, _time);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(st, interval.Token);
            try {
                await _pending.WaitAsync(wait.Token);
                Interlocked.Exchange(ref _signaled, 0);
            } catch (OperationCanceledException) when (interval.IsCancellationRequested && !st.IsCancellationRequested) {
                continue;
            } catch (OperationCanceledException) when (st.IsCancellationRequested) {
                return;
            }
        }
    }

    /// <summary>Drains due executions in ordered, bounded batches.</summary>
    public async Task DispatchPendingAsync(CancellationToken ct) {
        var asOf = _time.GetUtcNow().UtcDateTime;
        long? lastSweep = null;
        (DateTime StartTime, Guid Uid)? after = null;
        do {
            var now = _time.GetTimestamp();
            var sweep = lastSweep is not { } previous || _time.GetElapsedTime(previous, now) >= Interval;
            if (sweep) lastSweep = now;
            after = await DispatchBatchAsync(asOf, after, sweep, ct);
        } while (after is not null);
    }

    private async Task<(DateTime StartTime, Guid Uid)?> DispatchBatchAsync(
        DateTime asOf, (DateTime StartTime, Guid Uid)? after, bool sweep, CancellationToken ct
    ) {
        ct.ThrowIfCancellationRequested();
        List<(TExecution Row, MessageContext Context)>? due = null;
        (DateTime StartTime, Guid Uid) last = default;
        var count = 0;
        await using (var scope = services.CreateAsyncScope()) {
            var store = scope.ServiceProvider.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
            if (sweep) await store.FailOrphanedRunningAsync(_time.GetUtcNow().UtcDateTime, ct);
            await foreach (var row in store.ListDueAsync(asOf, BatchSize, after, ct)) {
                // Snapshot the cursor before claiming; a retry can rewrite StartTime on the row.
                last = (row.StartTime, row.Uid);
                count++;
                try {
                    var context = CaptureExecutionContext(scope.ServiceProvider, row);
                    (due ??= []).Add((row, context));
                } catch (Exception error) when (!ct.IsCancellationRequested) {
                    logger?.LogWarning(error, "Could not bind context for execution '{ExecutionUid}'.", row.Uid);
                }
            }
        }

        if (due is not null) {
            var limit = Math.Clamp(services.GetService<IOptions<SchemataSchedulingOptions>>()?.Value.MaxConcurrentExecutions ?? 4, 1, due.Count);
            var factory = services.GetRequiredService<IMessageExecutionScopeFactory>();
            var runner = services.GetRequiredService<IMessageExecutionScopeRunner>();
            using var gate = new SemaphoreSlim(limit, limit);
            await Task.WhenAll(due.Select(async pending => {
                await gate.WaitAsync(ct);
                ValueTask<Unit>? dispatch = null;
                try {
                    ct.ThrowIfCancellationRequested();
                    await runner.RunAsync(pending.Context, (provider, token) => {
                        var work = DispatchAsync(provider, factory, runner, pending.Context, pending.Row, token);
                        dispatch = work;
                        return work;
                    }, ct);
                } catch (Exception error) when (dispatch is null && !ct.IsCancellationRequested) {
                    // Before the runner hands off work, there is no possible claim to account for.
                    logger?.LogWarning(error, "Could not restore claim context for execution '{ExecutionUid}'.", pending.Row.Uid);
                } finally {
                    gate.Release();
                }
            }));
        }
        ct.ThrowIfCancellationRequested();
        return count >= BatchSize ? last : null;
    }

    private async ValueTask<Unit> DispatchAsync(
        IServiceProvider              serviceProvider,
        IMessageExecutionScopeFactory factory,
        IMessageExecutionScopeRunner runner,
        MessageContext               executionContext,
        TExecution                   execution,
        CancellationToken            ct
    ) {
        ct.ThrowIfCancellationRequested();
        var store = serviceProvider.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
        if (execution.SettlementState is not null) {
            await RecoverSettlementAsync(serviceProvider, store, runner, executionContext, execution, ct);
            return Unit.Value;
        }

        if (string.IsNullOrWhiteSpace(execution.JobKey)) {
            await MarkFailedAsync(store, execution, "Job execution is missing its JobKey.", ct);
            return Unit.Value;
        }

        var registry = serviceProvider.GetService<IScheduledJobRegistry>();
        var jobType  = registry?.Resolve(execution.JobKey);

        // A misconfigured policy condemns only this execution; the pass continues for other rows.
        ExecutionPolicy policy;
        try {
            policy = ResolvePolicy(serviceProvider, jobType);
        } catch (Exception error) {
            await MarkFailedAsync(store, execution, error.Message, ct);
            return Unit.Value;
        }

        // Claim the row before execution to serialize competing dispatchers; the lease bounds how
        // long a crashed claimant can hold the row. A lost race means another dispatcher won.
        var leaseExpire = _time.GetUtcNow().UtcDateTime.Add(policy.Lease);
        if (!await store.TryClaimAsync(execution, leaseExpire, ct)) {
            return Unit.Value;
        }

        await using var lease = new JobExecutionLease<TJob, TExecution>(runner, executionContext, execution,
            policy.Lease, _time, _executions, ct);
        try {
            await lease.VerifyClaimAsync();
            await RunPipelineAsync(serviceProvider, factory, executionContext, jobType, execution, policy, lease);
        } catch (OperationCanceledException) when (lease.Token.IsCancellationRequested) {
        }
        return Unit.Value;
    }

    private async Task RecoverSettlementAsync(
        IServiceProvider                     serviceProvider,
        IJobExecutionStore<TJob, TExecution> store,
        IMessageExecutionScopeRunner         runner,
        MessageContext                       executionContext,
        TExecution                           execution,
        CancellationToken                    ct
    ) {
        var registry = serviceProvider.GetService<IScheduledJobRegistry>();
        var jobType = execution.JobKey is null ? null : registry?.Resolve(execution.JobKey);
        ExecutionPolicy policy;
        try {
            policy = ResolvePolicy(serviceProvider, jobType);
        } catch (Exception error) {
            logger?.LogWarning(error,
                "Execution settlement '{ExecutionUid}' retains its envelope until the execution policy is repaired.",
                execution.Uid);
            return;
        }

        var leaseExpire = _time.GetUtcNow().UtcDateTime.Add(policy.Lease);
        if (!await store.TryReclaimSettlementAsync(execution, leaseExpire, ct)) {
            return;
        }

        JobExecutionResult<TJob> result;
        try {
            result = JobSettlement<TJob, TExecution>.RestoreResult(execution);
        } catch (InvalidOperationException error) {
            logger?.LogWarning(error,
                "Execution settlement '{ExecutionUid}' retains its envelope; the settlement envelope is incomplete.",
                execution.Uid);
            return;
        }
        var observePersistedJob = execution.OccurrenceTime is null || execution.SettlementOriginalJobState is not null;
        await using var lease = new JobExecutionLease<TJob, TExecution>(
            runner, executionContext, execution,
            policy.Lease, _time, _executions, ct);
        SettlementOutcome outcome;
        try {
            await lease.VerifyClaimAsync();
            var settlement = serviceProvider.GetRequiredService<IJobSettlement<TJob, TExecution>>();
            outcome = await settlement.SettleAsync(lease, null, lease.Token);
        } catch (OperationCanceledException) when (lease.Token.IsCancellationRequested) {
            return;
        }
        if (!outcome.ExecutionSettled || !outcome.ScheduleSettled) {
            if (outcome.Failure is not null) {
                logger?.LogWarning(outcome.Failure,
                    "Job settlement for execution '{ExecutionUid}' remains pending recovery.", execution.Uid);
            }

            if (!outcome.ExecutionSettled && outcome.Failure is not null and not AbortedException
                && execution.SettlementState is null) {
                ExceptionDispatchInfo.Capture(outcome.Failure).Throw();
            }

            return;
        }

        var job = observePersistedJob
            ? await LoadOrSynthesizeJobAsync(serviceProvider, execution, lease.Token)
            : result.Job;
        if (execution.OccurrenceTime is not null && job.ScheduleVersion != execution.ScheduleVersion) {
            job = result.Job;
        }

        var context = BuildContext(execution);
        var observers = serviceProvider.GetServices<IJobLifecycleObserver>();
        var exception = result.State == ExecutionState.Failed
            ? new InvalidOperationException(result.Error ?? "Job execution failed.")
            : null;
        await NotifyObserversAsync(job, context, observers, result.State, exception, lease.Token);
    }

    /// <summary>
    ///     Runs the advisor → observer → job-body pipeline for a claimed execution row, records the
    ///     terminal state, and stages the job-row result. Pipeline context and scheduling state
    ///     are sourced from the durable row. A failure before the job body (job resolution,
    ///     advisors, lifecycle publication) settles the claimed row as
    ///     <see cref="ExecutionState.Failed" /> through the same finalize owner. A job-body
    ///     failure with attempts remaining is requeued with backoff and no observer fires until
    ///     the attempt that exhausts <see cref="ExecutionPolicy.MaxAttempts" />, which settles
    ///     <see cref="ExecutionState.Failed" /> and notifies
    ///     <see cref="IJobLifecycleObserver.OnFailedAsync" />.
    /// </summary>
    private async Task RunPipelineAsync(
        IServiceProvider                    claimServices,
        IMessageExecutionScopeFactory       factory,
        MessageContext                      executionContext,
        Type?                               jobType,
        TExecution                          execution,
        ExecutionPolicy                     policy,
        JobExecutionLease<TJob, TExecution> lease
    ) {
        var ct = lease.Token;
        if (jobType is null) {
            await lease.TransitionAsync(current => MarkFailedAsync(current, execution, $"Job key '{execution.JobKey}' is not registered.", ct), ct);
            return;
        }

        MessageExecutionScope? rowScope = null;
        try {
            rowScope = await factory.CreateAsync(executionContext, ct);
            await rowScope.RestoreAsync(executionContext, ct);
        } catch (Exception ex) {
            await using var failedScope = rowScope;
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;

            var failedJob = await LoadOrSynthesizeJobAsync(claimServices, execution, ct);
            await FinalizeAsync(claimServices, failedJob, execution, ExecutionState.Failed, ex, ex,
                null, BuildContext(execution), lease, ct);
            return;
        }
        await using var bodyScope = rowScope;
        var serviceProvider = bodyScope.Services;

        TJob?       job     = null;
        JobContext? context = null;
        IEnumerable<IJobLifecycleObserver> observers = [];
        AdviseResult advise;
        var adviceCtx = new AdviceContext(serviceProvider);
        try {
            lease.ThrowIfOwnershipLost();
            observers = serviceProvider.GetServices<IJobLifecycleObserver>();
            job     = await LoadOrSynthesizeJobAsync(serviceProvider, execution, ct);
            context = BuildContext(execution, job);

            advise = await Advisor.For<IJobExecutionAdvisor>().RunAsync(adviceCtx, context, ct);
            if (advise == AdviseResult.Continue) {
                foreach (var observer in observers) {
                    await observer.OnTriggeredAsync(job, context, ct);
                }
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Host shutdown mid-setup leaves the claimed row Running for a later pass to reclaim.
            throw;
        } catch (Exception ex) {
            job     ??= SynthesizeJob(execution);
            context ??= BuildContext(execution);
            await FinalizeAsync(serviceProvider, job, execution, ExecutionState.Failed, ex, ex, observers, context, lease, ct);
            return;
        }

        switch (advise) {
            case AdviseResult.Continue:
                break;
            case AdviseResult.Handle:
            default:
                await FinalizeAsync(serviceProvider, job, execution, ExecutionState.Skipped, null, null, observers,
                    context, lease, ct);
                return;
            case AdviseResult.Block:
                await FinalizeAsync(serviceProvider, job, execution, ExecutionState.Blocked, null, null, observers,
                    context, lease, ct);
                return;
        }


        try {
            var scheduledJob = (IScheduledJob)serviceProvider.GetRequiredService(jobType);
            lease.ThrowIfOwnershipLost();
            await scheduledJob.ExecuteAsync(context, adviceCtx, ct);
            lease.ThrowIfOwnershipLost();
            execution.Output = context.Execution?.Output;
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            return;
        } catch (Exception ex) {
            if (execution.Attempt < policy.MaxAttempts) {
                var now = _time.GetUtcNow().UtcDateTime;
                var next = now.Add(SchedulingRetry.Delay(policy.Backoff, execution.Attempt, policy.Jitter, DateTime.MaxValue - now));
                if (await lease.TransitionAsync(current => {
                    execution.RecentError = ex.Message;
                    return current.TryRequeueAsync(execution, next, ct);
                }, ct)) {
                    logger?.LogInformation("Execution '{ExecutionUid}' failed attempt {Attempt}; requeued for {NextStartUtc}.",
                                           execution.Uid, execution.Attempt, next);
                }

                return;
            }

            await FinalizeAsync(serviceProvider, job, execution, ExecutionState.Failed, ex, ex, observers,
                context, lease, ct);
            return;
        }
        await FinalizeAsync(serviceProvider, job, execution, ExecutionState.Succeeded, null, null, observers,
            context, lease, ct);
    }


    /// <summary>
    ///     Hands the claimed execution and its terminal result to the settlement owner, then runs
    ///     the matching lifecycle observers against the post-write job fields. The claimed
    ///     <paramref name="execution" /> instance carries its expected concurrency token, so a
    ///     concurrent cancellation aborts finalization instead of overwriting it.
    /// </summary>
    private async Task FinalizeAsync(
        IServiceProvider                     serviceProvider,
        TJob                                 job,
        TExecution                           execution,
        ExecutionState                       state,
        Exception?                           settlementError,
        Exception?                           notificationException,
        IEnumerable<IJobLifecycleObserver>?  observers,
        JobContext                           context,
        JobExecutionLease<TJob, TExecution>  lease,
        CancellationToken                    ct
    ) {
        var settlement = serviceProvider.GetRequiredService<IJobSettlement<TJob, TExecution>>();
        var outcome = await settlement.SettleAsync(
            lease, new(job, state, _time.GetUtcNow().UtcDateTime, settlementError?.Message), ct);

        if (!outcome.ExecutionSettled || !outcome.ScheduleSettled) {
            if (outcome.Failure is not null) {
                logger?.LogWarning(outcome.Failure,
                    "Job settlement for execution '{ExecutionUid}' remains pending recovery.", execution.Uid);
            }

            if (!outcome.ExecutionSettled && outcome.Failure is not null and not AbortedException
                && execution.SettlementState is null) {
                ExceptionDispatchInfo.Capture(outcome.Failure).Throw();
            }

            return;
        }

        await NotifyObserversAsync(job, context, observers ?? serviceProvider.GetServices<IJobLifecycleObserver>(),
            state, notificationException, ct);
    }

    private async Task NotifyObserversAsync(
        TJob                            job,
        JobContext                      context,
        IEnumerable<IJobLifecycleObserver> observers,
        ExecutionState                  state,
        Exception?                      notificationException,
        CancellationToken               ct
    ) {
        foreach (var observer in observers) {
            try {
                switch (state) {
                    case ExecutionState.Succeeded:
                        await observer.OnSucceededAsync(job, context, ct);
                        break;
                    case ExecutionState.Failed when notificationException is { } failure:
                        await observer.OnFailedAsync(job, context, failure, ct);
                        break;
                    case ExecutionState.Blocked:
                        await observer.OnBlockedAsync(job, context, ct);
                        break;
                    case ExecutionState.Skipped:
                        await observer.OnSkippedAsync(job, context, ct);
                        break;
                }
            } catch (Exception observerEx) {
                logger?.LogWarning(observerEx, "Lifecycle observer threw while finalizing job '{JobName}'.", job.Name);
            }
        }
    }

    private async Task<TJob> LoadOrSynthesizeJobAsync(
        IServiceProvider serviceProvider,
        TExecution       execution,
        CancellationToken ct
    ) {
        var canonical = execution.Job;
        if (!string.IsNullOrWhiteSpace(canonical)) {
            var jobs = serviceProvider.GetRequiredService<IRepository<TJob>>();
            var existing = await jobs.FirstOrDefaultAsync(
                q => q.Where(j => j.CanonicalName == canonical), ct, new(IgnoreCache: true));
            if (existing is not null) {
                return existing;
            }
        }

        return SynthesizeJob(execution);
    }

    // One-shot triggers and durable operations carry no persisted job row; the transient
    // shell gives the advisor / observer pipeline a job to reason about. CanonicalName mirrors
    // execution.Job so downstream lookups stay consistent.
    private static TJob SynthesizeJob(TExecution execution) {
        return new() {
            MessageContext = execution.MessageContext is null ? null : new(execution.MessageContext),
            CanonicalName = execution.Job,
            Subject       = execution.Subject,
            JobKey        = execution.JobKey,
            ArgsJson      = execution.ArgsJson,
            ScheduleType  = ScheduleType.OneTime,
            Replay        = false,
            State         = JobState.Active,
        };
    }

    private static MessageContext CaptureExecutionContext(IServiceProvider serviceProvider, TExecution execution) {
        var saved = new MessageContext(execution.MessageContext ?? new());
        return serviceProvider.GetRequiredService<IMessageExecutionScopeFactory>().BindToCurrentScope(serviceProvider, saved);
    }

    private static JobContext BuildContext(TExecution execution, TJob? job = null) {
        return new() {
            Job          = execution.Job,
            Subject      = execution.Subject,
            ExecutionUid = execution.Uid,
            StartTime    = execution.StartTime,
            Method       = execution.Method,
            JobKey       = execution.JobKey,
            ArgsJson     = execution.ArgsJson,
            Variables    = execution.Variables ?? new Dictionary<string, string?>(),
            Execution    = execution,
            OccurrenceJob = execution.OccurrenceTime is not null && job is { Key: not null } ? job : null,
        };
    }

    internal bool TryCancel(Guid executionUid) {
        return _executions.Cancel(executionUid.ToString("n"));
    }

    private async Task<bool> MarkFailedAsync(
        IJobExecutionStore<TJob, TExecution> store,
        TExecution                           execution,
        string                               error,
        CancellationToken                    ct
    ) {
        execution.State       = ExecutionState.Failed;
        execution.EndTime     = _time.GetUtcNow().UtcDateTime;
        execution.RecentError = error;

        // Another dispatcher transitioning the row first is honoured by the settle.
        return await store.TrySettleAsync(execution, ct);
    }

    /// <summary>
    ///     Resolves the lease, retry ceiling, and backoff for <paramref name="jobType" /> from its
    ///     <see cref="JobRegistration" /> on <see cref="SchemataSchedulingOptions.Jobs" />, falling
    ///     back to one attempt and the option defaults when the job has no registration.
    /// </summary>
    private static ExecutionPolicy ResolvePolicy(IServiceProvider provider, Type? jobType) {
        var options = provider.GetService<IOptions<SchemataSchedulingOptions>>()?.Value;
        JobRegistration? registration = null;
        if (jobType is not null && options is not null) {
            foreach (var candidate in options.Jobs) {
                if (candidate.JobType != jobType) continue;
                if (candidate.Schedule is not null) {
                    registration = candidate;
                    break;
                }
                registration ??= candidate;
            }
        }

        var lease = registration?.Lease ?? options?.ExecutionLease ?? DefaultLease;
        if (lease <= TimeSpan.Zero) {
            throw new InvalidOperationException("Execution lease must be greater than zero.");
        }

        var maxAttempts = registration?.MaxAttempts ?? 1;
        var backoff     = registration?.RetryBackoff ?? DefaultBackoff;
        return new(maxAttempts < 1 ? 1 : maxAttempts, backoff, lease, options?.RetryJitterFactor ?? 0.2);
    }

    /// <summary>Lease and retry settings resolved for one job type at dispatch time.</summary>
    internal readonly record struct ExecutionPolicy(int MaxAttempts, TimeSpan Backoff, TimeSpan Lease, double Jitter);
}
