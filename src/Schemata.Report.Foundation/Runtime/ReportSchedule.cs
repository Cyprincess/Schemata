using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Report.Foundation.Definitions;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Report.Foundation.Runtime;

/// <summary>
///     Staged schedule settings for one mutation, including when the same transaction applies
///     several changes to an entity.
/// </summary>
internal sealed record ReportScheduleProjection(
    string?            Name,
    string?            CanonicalName,
    bool               Periodic,
    bool               Deleted,
    ReportScheduleKind ScheduleKind,
    string?            CronExpression,
    long?              IntervalTicks
)
{
    internal static ReportScheduleProjection Capture(SchemataReport report) {
        return new(report.Name, report.CanonicalName, report.Periodic, report is ISoftDelete { DeleteTime: not null },
            report.ScheduleKind, report.CronExpression, report.IntervalTicks);
    }

    internal bool ActivePeriodic => Periodic && !Deleted;
    internal string SlotKey => ReportJobKeyResolver.Slot(CanonicalName, Name);

    internal bool Matches(SchemataJob job) =>
        job.State == JobState.Active && job.NextRunTime is not null && MatchesCadence(job);

    internal bool MatchesCadence(SchemataJob job) =>
        string.Equals(job.Key, SlotKey, StringComparison.Ordinal)
        && string.Equals(job.Subject, CanonicalName, StringComparison.Ordinal)
        && (ScheduleKind switch {
            ReportScheduleKind.Cron => job.ScheduleType == ScheduleType.Cron
                && string.Equals(job.CronExpression, CronExpression, StringComparison.Ordinal),
            ReportScheduleKind.Periodic => job.ScheduleType == ScheduleType.Periodic
                && job.IntervalTicks == IntervalTicks && job.AnchorTime is null,
            _ => false,
        });

    internal static bool IsReportJob(SchemataJob job) =>
        job.ScheduleType is ScheduleType.Cron or ScheduleType.Periodic
        && job.AnchorTime is null
        && string.IsNullOrWhiteSpace(job.ArgsJson)
        && job.Variables is { Count: 1 } variables
        && variables.TryGetValue("report", out var target)
        && !string.IsNullOrWhiteSpace(target)
        && string.Equals(job.Key, ReportJobKeyResolver.Slot(null, target), StringComparison.Ordinal)
        && (job.Subject is null || string.Equals(job.Subject, target, StringComparison.Ordinal));
}

/// <summary>Arms and disarms report schedules through the closed job entity types.</summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
internal static class ReportSchedule<TJob, TExecution>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    internal static (ScheduleDeclaration<TJob> Declaration, string Name) CreateDeclaration(
        ReportScheduleProjection projection, string jobKey
    ) {
        var name = GetName(projection.Name);
        return (new(
            CreateJob(projection, name, jobKey),
            new Dictionary<string, string?> {
                ["report"] = projection.CanonicalName ?? name,
            }), name);
    }

    internal static async Task ReconcileAsync(
        IScheduler<TJob, TExecution>             scheduler,
        Func<ValueTask<ReportScheduleSelection>> select,
        HashSet<string>                          slots,
        string                                   jobKey,
        AdviceContext                            parent,
        CancellationToken                        ct,
        Guid                                     mutationUid = default
    ) {
        var selection = await select();
        TJob? armed = null;
        List<TJob>? paused = null;
        for (var attempt = 0; attempt < 4; attempt++) {
            var effective = selection.Effective is { ActivePeriodic: true } winner ? winner : null;
            var mayArm = selection.Arm != ReportScheduleArm.None && !selection.Superseded;
            List<TJob>? candidates = null;
            TJob? scheduled = null;
            if (selection.Superseded) {
                if (armed is { Key: { } slot } && effective?.Matches(armed) != true
                 && await FindJobAsync(slot, parent, ct) is { } installed
                 && installed.Uid == armed.Uid && installed.ScheduleVersion == armed.ScheduleVersion && CanDisarm(installed, jobKey)) {
                    candidates = [installed];
                }
            } else {
                if (selection.Effective is { } current) slots.Add(current.SlotKey);
                foreach (var slot in slots) {
                    var job = await FindJobAsync(slot, parent, ct);
                    if (slot == effective?.SlotKey) {
                        scheduled = job;
                    } else if (job is not null && CanDisarm(job, jobKey)) {
                        (candidates ??= []).Add(job);
                    }
                }
            }

            TJob? restore = null;
            if (selection.Superseded && mutationUid != Guid.Empty && selection.OwnerUid == mutationUid
             && effective is not null && paused?.FindLast(effective.Matches) is { } previous) {
                scheduled = await FindJobAsync(effective.SlotKey, parent, ct);
                if (scheduled is { State: JobState.Paused, NextRunTime: not null } && scheduled.Uid == previous.Uid
                 && OwnsJob(scheduled, jobKey) && effective.MatchesCadence(scheduled)) {
                    restore = scheduled;
                }
            }
            var claim = selection.Arm == ReportScheduleArm.Claim && armed is null;
            var arm = effective is not null && (mayArm ? NeedsArm(effective, scheduled, jobKey, claim) : restore is not null);
            if (!arm && candidates is null) return;

            var fresh = await select();
            if (selection == fresh) {
                try {
                    if (candidates is not null) {
                        foreach (var candidate in candidates) {
                            await DisarmAsync(scheduler, candidate, parent, ct);
                            if (candidate.State == JobState.Active) (paused ??= []).Add(candidate);
                        }
                    }
                    if (arm && effective is not null) {
                        armed = await ArmAsync(scheduler, effective, scheduled, jobKey, parent, ct, restore);
                    }
                    fresh = await select();
                    if (selection == fresh) return;
                } catch (ScheduleRevisionConflictException) {
                    fresh = await select();
                }
            }
            selection = fresh;
        }

        throw new AbortedException();
    }

    private static async Task<TJob> ArmAsync(
        IScheduler<TJob, TExecution> scheduler,
        ReportScheduleProjection     projection,
        TJob?                        observed,
        string                       jobKey,
        AdviceContext                parent,
        CancellationToken            ct,
        TJob?                        restore
    ) {
        var (declaration, _) = CreateDeclaration(projection, jobKey);
        var revision = observed is null ? default : new ScheduleRevision(observed.Uid, observed.ScheduleVersion);
        if (restore is null) return await ScheduleAsync(scheduler, parent, ct);

        // The job may have fired before the pause committed. Resume from the paused row's progress and context.
        declaration.Job.NextRunTime = restore.NextRunTime;
        var runner = parent.ServiceProvider.GetRequiredService<IMessageExecutionScopeRunner>();
        return await runner.RunAsync(new MessageContext(restore.MessageContext ?? []), (services, token) =>
            ScheduleAsync(services.GetRequiredService<IScheduler<TJob, TExecution>>(), new AdviceContext(services), token), ct);

        async ValueTask<TJob> ScheduleAsync(IScheduler<TJob, TExecution> target, AdviceContext context, CancellationToken token) {
            await target.ScheduleAsync(declaration.Job, declaration.Variables, context, token, revision);
            return declaration.Job;
        }
    }

    internal static Task DisarmAsync(
        IScheduler<TJob, TExecution> scheduler,
        TJob                         job,
        AdviceContext                parent,
        CancellationToken            ct
    ) =>
        scheduler.UnscheduleAsync(GetName(job.CanonicalName), parent, ct, new(job.Uid, job.ScheduleVersion));

    private static bool CanDisarm(TJob job, string jobKey) =>
        job is { State: JobState.Active or JobState.Completed, CanonicalName.Length: > 0 } && OwnsJob(job, jobKey);

    private static bool NeedsArm(ReportScheduleProjection projection, TJob? job, string jobKey, bool claim) =>
        job is null || (OwnsJob(job, jobKey) && (claim || !projection.Matches(job)));

    internal static async Task<List<TJob>> ObserveActiveAsync(
        string jobKey, AdviceContext parent, CancellationToken ct
    ) {
        var jobs = parent.ServiceProvider.GetRequiredService<IRepository<TJob>>();
        List<TJob> active = [];
        await foreach (var job in jobs.ListAsync(
            query => query.Where(row => row.State == JobState.Active && row.JobKey == jobKey
                                      && row.Key != null && row.Key.StartsWith(ReportJobKeyResolver.SlotPrefix)),
            ct, new(IgnoreCache: true))) {
            if (CanDisarm(job, jobKey)) active.Add(job);
        }

        return active;
    }

    internal static async ValueTask<ReportScheduleProjection?> ResolveCurrentAsync(
        IReportDefinitionStore store, string target, CancellationToken ct, string? subject = null
    ) {
        return await store.FindScheduledAsync(target, ct, subject) is { } selected
            ? ReportScheduleProjection.Capture(selected.Report)
            : null;
    }

    internal static ValueTask<TJob?> FindJobAsync(string slot, AdviceContext parent, CancellationToken ct) {
        return parent.ServiceProvider.GetRequiredService<IRepository<TJob>>().FirstOrDefaultAsync(
            query => query.Where(row => row.Key == slot), ct, new(IgnoreCache: true));
    }

    internal static async ValueTask<SchemataJob?> ReadJobAsync(IServiceProvider services, string canonicalName, CancellationToken ct) =>
        await services.GetRequiredService<IRepository<TJob>>().FirstOrDefaultAsync(
            query => query.Where(row => row.CanonicalName == canonicalName), ct, new(IgnoreCache: true));

    private static bool OwnsJob(TJob job, string jobKey) =>
        string.Equals(job.JobKey, jobKey, StringComparison.Ordinal) && ReportScheduleProjection.IsReportJob(job);

    private static TJob CreateJob(ReportScheduleProjection projection, string name, string jobKey) {
        var job = new TJob {
            Key           = projection.SlotKey,
            JobKey        = jobKey,
            Subject       = projection.CanonicalName,
            State         = JobState.Active,
        };
        ScheduleDefinitionMapper.ApplyToJob(CreateDefinition(projection, name), job);
        return job;
    }

    private static IScheduleDefinition CreateDefinition(ReportScheduleProjection projection, string name) {
        return projection.ScheduleKind switch {
            ReportScheduleKind.Cron when !string.IsNullOrWhiteSpace(projection.CronExpression) => new CronSchedule(projection.CronExpression),
            ReportScheduleKind.Cron => throw new InvalidOperationException($"Periodic report '{name}' requires a cron expression."),
            ReportScheduleKind.Periodic when projection.IntervalTicks is > 0 => new PeriodicSchedule(TimeSpan.FromTicks(projection.IntervalTicks.Value)),
            ReportScheduleKind.Periodic => throw new InvalidOperationException($"Periodic report '{name}' requires a positive interval."),
            var kind => throw new InvalidOperationException($"Periodic report '{name}' has an unsupported schedule kind '{kind}'."),
        };
    }

    private static string GetName(string? name) {
        return !string.IsNullOrWhiteSpace(name)
            ? name
            : throw new InvalidOperationException("Periodic report requires a name.");
    }
}
