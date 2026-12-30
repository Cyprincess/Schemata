using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation.Handlers;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation;

/// <summary>
///     Populates the <see cref="IScheduledJobRegistry" /> from <see cref="SchemataSchedulingOptions.Jobs" />
///     on start, then arms each scheduled registration and reloads persisted
///     <see cref="JobState.Active" /> jobs so the schedule survives a host restart. Registry
///     population runs in <see cref="StartAsync" /> so it completes before the dispatcher's first
///     pass, which resolves job keys for any persisted due rows.
/// </summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
public sealed class SchedulingInitializer<TJob, TExecution> : IHostedService
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    private readonly ILogger<SchedulingInitializer<TJob, TExecution>>? _logger;
    private readonly IOptions<SchemataSchedulingOptions> _options;
    private readonly IScheduledJobRegistry               _registry;
    private readonly IScheduler<TJob, TExecution>        _scheduler;
    private readonly IServiceProvider                    _services;
    private readonly TimeProvider                        _time;

    public SchedulingInitializer(
        IScheduler<TJob, TExecution>                        scheduler,
        IOptions<SchemataSchedulingOptions>                 options,
        IServiceProvider                                    services,
        IScheduledJobRegistry                               registry,
        ILogger<SchedulingInitializer<TJob, TExecution>>?   logger       = null,
        TimeProvider?                                       time = null
    ) {
        _scheduler = scheduler;
        _options   = options;
        _services  = services;
        _registry  = registry;
        _logger    = logger;
        _time      = time ?? TimeProvider.System;
    }

    public async Task StartAsync(CancellationToken ct) {
        // The dispatcher cannot claim a single row without an execution store, so a missing
        // backend is a startup error, not a dispatch-time surprise.
        await using (var scope = _services.CreateAsyncScope()) {
            scope.ServiceProvider.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
        }

        _registry.RegisterAll(_options.Value.Jobs.Select(j => j.JobType));
        await _scheduler.StartAsync(ct);
        // A failed write may already have committed. Startup retries only the Active snapshot read.
        var active = await ListActiveJobsAsync(ct);
        await FailOrphanedRunningAsync(ct);
        await ReconcileAsync(active, ct);
    }

    private async Task ReconcileAsync(List<TJob> active, CancellationToken ct) {
        var bySlot = new Dictionary<string, TJob>(StringComparer.Ordinal);
        var byName = new Dictionary<string, TJob>(StringComparer.Ordinal);
        foreach (var job in active) {
            if (job.Key is { } slot) bySlot.TryAdd(slot, job);
            if (!string.IsNullOrWhiteSpace(job.CanonicalName)) byName.TryAdd(job.CanonicalName, job);
            if (!string.IsNullOrWhiteSpace(job.Name)) byName.TryAdd(job.Name, job);
        }

        var usedSlots = new HashSet<string>(StringComparer.Ordinal);
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var usedRows  = new HashSet<Guid>();
        await using var scope = _services.CreateAsyncScope();
        var parent = new AdviceContext(scope.ServiceProvider);
        foreach (var source in scope.ServiceProvider.GetServices<IScheduleStartupSource<TJob, TExecution>>()) {
            await foreach (var declaration in source.ListAsync(ct)) {
                await ApplyAsync(declaration.Job, declaration.Variables, declaration.Expected);
            }
        }

        foreach (var registration in _options.Value.Jobs) {
            if (registration.Schedule is not { } definition) continue;

            var jobKey = _registry.ResolveKey(registration.JobType);
            if (string.IsNullOrWhiteSpace(jobKey)) {
                _logger?.LogWarning("Scheduled job '{JobType}' resolved no key and was not armed.", registration.JobType);
                continue;
            }

            var job = new TJob { Key = $"registration:{jobKey}", JobKey = jobKey, State = JobState.Active };
            ScheduleDefinitionMapper.ApplyToJob(definition, job, _time);
            await ApplyAsync(job, null);
        }

        foreach (var job in active) {
            if (!usedRows.Contains(job.Uid) && !string.IsNullOrWhiteSpace(job.CanonicalName ?? job.Name)) {
                await _scheduler.RescheduleAsync(job, ct);
            }
        }

        async Task ApplyAsync(TJob job, IReadOnlyDictionary<string, string?>? variables, ScheduleRevision? expected = null) {
            TJob? persisted = null;
            if (job.Key is { } slot) {
                if (!usedSlots.Add(slot)) return;
                bySlot.TryGetValue(slot, out persisted);
            } else {
                var canonical = job.CanonicalName;
                var name = job.Name;
                if ((canonical is not null && usedNames.Contains(canonical)) || (name is not null && usedNames.Contains(name))) return;
                if (canonical is not null) byName.TryGetValue(canonical, out persisted);
                if (persisted is null && name is not null) byName.TryGetValue(name, out persisted);
            }

            if (expected is { } revision) {
                if (revision == default) {
                    persisted = null;
                } else if (persisted is null || revision != new ScheduleRevision(persisted.Uid, persisted.ScheduleVersion)) {
                    var repository = scope.ServiceProvider.GetRequiredService<IRepository<TJob>>();
                    persisted = await DefaultScheduleJobHandler<TJob, TExecution>.FindSlotAsync(repository, job, ct);
                    if (persisted is null || revision != new ScheduleRevision(persisted.Uid, persisted.ScheduleVersion)) return;
                }
            }

            if (persisted is not null) {
                if (usedRows.Contains(persisted.Uid)) return;
                job.Variables = variables is null ? null : new Dictionary<string, string?>(variables, StringComparer.Ordinal);
                if (DefaultScheduleJobHandler<TJob, TExecution>.HasUnchangedEffectiveDefinition(persisted, job)) {
                    await _scheduler.RescheduleAsync(persisted, ct);
                    Consume(persisted);
                    return;
                }
            }

            try {
                await _scheduler.ScheduleAsync(job, variables, parent, ct, expected);
            } catch (ScheduleRevisionConflictException) when (expected is not null) {
                return;
            }
            if (persisted is not null) Consume(persisted);
            Consume(job);
        }

        void Consume(TJob job) {
            if (job.Uid != Guid.Empty) usedRows.Add(job.Uid);
            if (job.Key is { } slot) usedSlots.Add(slot);
            if (!string.IsNullOrWhiteSpace(job.CanonicalName)) usedNames.Add(job.CanonicalName);
            if (!string.IsNullOrWhiteSpace(job.Name)) usedNames.Add(job.Name);
        }
    }

    private async Task RetryAsync(Func<Task> work, CancellationToken ct) {
        var attempts = Math.Max(1, _options.Value.StartupRetryAttempts);
        for (var attempt = 1; ; attempt++) {
            ct.ThrowIfCancellationRequested();
            try {
                await work();
                return;
            } catch (Exception error) when (attempt < attempts && !ct.IsCancellationRequested && IsTransient(error)) {
                _logger?.LogWarning(error, "Loading durable schedules failed on attempt {Attempt}; retrying.", attempt);
                var delay = SchedulingRetry.Delay(TimeSpan.FromMilliseconds(100), 1 << Math.Min(attempt - 1, 6),
                                                   _options.Value.RetryJitterFactor, TimeSpan.FromSeconds(5));
                await Task.Delay(delay, _time, ct);
            }
        }
    }

    private static bool IsTransient(Exception exception) {
        var transient = false;
        for (var error = exception; error is not null; error = error.InnerException) {
            if (error is OperationCanceledException) return false;
            transient |= error is AbortedException or DbException { IsTransient: true };
        }
        return transient || DatabaseErrorClassifier.IsTransientConflict(exception);
    }

    /// <summary>
    ///     Fails inline operations with expired ownership. Live leases remain owned, and rows
    ///     without ownership evidence are left unchanged. Scheduled executions recover when
    ///     dispatchers reclaim their expired leases.
    /// </summary>
    private async Task FailOrphanedRunningAsync(CancellationToken ct) {
        await using var scope = _services.CreateAsyncScope();
        var       store = scope.ServiceProvider.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
        await store.FailOrphanedRunningAsync(_time.GetUtcNow().UtcDateTime, ct);
    }

    public Task StopAsync(CancellationToken ct) => _scheduler.StopAsync(ct);

    private async Task<List<TJob>> ListActiveJobsAsync(CancellationToken ct) {
        var active = new List<TJob>();
        await RetryAsync(async () => {
            active.Clear();
            await using var scope = _services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IJobExecutionStore<TJob, TExecution>>();
            await foreach (var job in store.ListActiveJobsAsync(ct)) {
                job.MessageContext = new(SchedulingHandlerSupport<TJob, TExecution>.BindJobContext(scope.ServiceProvider, job).Items);
                active.Add(job);
            }
        }, ct);
        return active;
    }

}
