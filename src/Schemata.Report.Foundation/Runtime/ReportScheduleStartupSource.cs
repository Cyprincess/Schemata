using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Report.Foundation.Definitions;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Report.Foundation.Runtime;

/// <summary>Supplies effective periodic report schedules to Scheduling during host startup.</summary>
/// <typeparam name="TJob">The persisted job entity type registered by the host.</typeparam>
/// <typeparam name="TExecution">The persisted execution entity type registered by the host.</typeparam>
public sealed class ReportScheduleStartupSource<TJob, TExecution>(IReportDefinitionStore store, IServiceProvider services)
    : IScheduleStartupSource<TJob, TExecution>
    where TJob : SchemataJob, new()
    where TExecution : SchemataJobExecution, new()
{
    public async IAsyncEnumerable<ScheduleDeclaration<TJob>> ListAsync([EnumeratorCancellation] CancellationToken ct = default) {
        var scheduler = services.GetService<IScheduler<TJob, TExecution>>();
        var declared = scheduler is null ? null : new HashSet<string>(StringComparer.Ordinal);
        var parent = new AdviceContext(services);
        var jobKey = scheduler is null ? null : ReportJobKeyResolver.ResolveEffectiveKey(services);
        var candidates = jobKey is null ? null : await ReportSchedule<TJob, TExecution>.ObserveActiveAsync(jobKey, parent, ct);
        await foreach (var report in store.ListPeriodicAsync(ct)) {
            var projection = ReportScheduleProjection.Capture(report);
            if (!projection.ActivePeriodic) continue;
            jobKey ??= ReportJobKeyResolver.ResolveEffectiveKey(services);
            var (declaration, target) = ReportSchedule<TJob, TExecution>.CreateDeclaration(projection, jobKey);
            if (scheduler is null || declared is null) {
                yield return declaration;
                continue;
            }

            var slot = projection.SlotKey;
            var observed = await ReportSchedule<TJob, TExecution>.FindJobAsync(slot, parent, ct);
            if (observed is not null && !ReportScheduleProjection.IsReportJob(observed)) continue;

            var current = await ReportSchedule<TJob, TExecution>.ResolveCurrentAsync(store, target, ct);
            if (current == projection) {
                declared.Add(slot);
                yield return declaration with {
                    Expected = observed is null ? default(ScheduleRevision) : new(observed.Uid, observed.ScheduleVersion),
                };

                current = await ReportSchedule<TJob, TExecution>.ResolveCurrentAsync(store, target, ct);
                if (current == projection) continue;
            }

            await ReportSchedule<TJob, TExecution>.ReconcileAsync(scheduler, SelectAsync, [slot], jobKey, parent, ct);

            async ValueTask<ReportScheduleSelection> SelectAsync() =>
                new(await ReportSchedule<TJob, TExecution>.ResolveCurrentAsync(store, target, ct));
        }

        if (scheduler is null || declared is null || candidates is null || jobKey is null) yield break;

        foreach (var candidate in candidates) {
            if (candidate.Key is not { } slot || declared.Contains(slot)
             || candidate.Variables?.GetValueOrDefault("report") is not { } target) continue;

            var current = await ReportSchedule<TJob, TExecution>.ResolveCurrentAsync(store, target, ct, candidate.Subject);
            if (current is { ActivePeriodic: true } && current.SlotKey == slot) continue;
            try {
                await ReportSchedule<TJob, TExecution>.DisarmAsync(scheduler, candidate, parent, ct);
            } catch (ScheduleRevisionConflictException) {
                // Startup cleanup only owns its observed generation.
                continue;
            }

            current = await ReportSchedule<TJob, TExecution>.ResolveCurrentAsync(store, target, ct, candidate.Subject);
            if (current is not { ActivePeriodic: true } || current.SlotKey != slot) continue;
            await ReportSchedule<TJob, TExecution>.ReconcileAsync(scheduler, SelectAsync, [slot], jobKey, parent, ct);

            async ValueTask<ReportScheduleSelection> SelectAsync() {
                var effective = await ReportSchedule<TJob, TExecution>.ResolveCurrentAsync(store, target, ct, candidate.Subject);
                return new(effective?.SlotKey == slot ? effective : null);
            }
        }
    }
}
