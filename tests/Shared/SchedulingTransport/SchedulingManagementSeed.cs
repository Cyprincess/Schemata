using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Tests.SchedulingTransport;

internal static class SchedulingManagementSeed
{
    internal static async Task<(SchemataJob Hidden, SchemataJob Visible, SchemataJobExecution Pending,
        SchemataJobExecution Terminal, SchemataJobExecution VisibleOperation)> SeedPolicyAsync(IServiceProvider services, CancellationToken ct) {
        var hidden = Job("hidden-job");
        var visible = Job("visible-job");
        var pending = Execution("hidden-pending", ExecutionState.Pending);
        var terminal = Execution("hidden-terminal", ExecutionState.Succeeded);
        var visibleOperation = Execution("visible-terminal", ExecutionState.Succeeded);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
        db.SchemataJobs.AddRange(hidden, visible);
        db.SchemataJobExecutions.AddRange(pending, terminal, visibleOperation);
        await db.SaveChangesAsync(ct);
        return (hidden, visible, pending, terminal, visibleOperation);
    }

    internal static async Task<SchemataJobExecution[]> SeedOutputAsync(IServiceProvider services, CancellationToken ct) {
        string?[] output = ["plain text", "null", null, "\"quoted\"", " \n{ \"k\": 1 }\t"];
        var rows = output.Select((text, index) => {
            var row = Execution($"exact-output-{index}", ExecutionState.Succeeded);
            row.Output = text;
            return row;
        }).ToArray();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
        db.SchemataJobExecutions.AddRange(rows);
        await db.SaveChangesAsync(ct);
        return rows;
    }

    internal static SchemataJob Job(string name) => new() {
        Uid = Guid.NewGuid(), Name = name, CanonicalName = $"jobs/{name}", State = JobState.Active,
        JobKey = SecurityProbeJob.Key, Variables = new() { ["value"] = "original" },
    };

    private static SchemataJobExecution Execution(string name, ExecutionState state) => new() {
        Uid = Guid.NewGuid(), Name = name, CanonicalName = $"operations/{name}", State = state,
        StartTime = DateTime.UtcNow.AddHours(1), Method = "security-test",
    };
}
