using System;
using System.IO;
using System.Threading.Tasks;
using LinqToDB;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Tests.SchedulingTransport;

internal sealed class SchedulingLinkFactory(LinqToDbSchedulingDatabase? native = null) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment("Testing");
        builder.UseContentRoot(Path.GetDirectoryName(typeof(Program).Assembly.Location)!);
        if (native is not null) builder.ConfigureServices(native.Register);
    }
}

internal static class SchedulingLinkSeed
{
    private static readonly DateTime Anchor = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    internal static async Task<(SchemataJob Owner, NestedExecution Related, NestedExecution Subject)> SeedNestedAsync(IServiceProvider services) {
        var owner = Job();
        var other = Job();
        var related = Nested(owner, "related");
        var subject = Nested(other, "subject");
        owner.Subject = subject.CanonicalName;
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<NestedSchedulingDbContext>();
        database.Jobs.AddRange(owner, other);
        database.Executions.AddRange(related, subject);
        await database.SaveChangesAsync();
        return (owner, related, subject);

        static NestedExecution Nested(SchemataJob job, string name) => new() {
            Uid = Guid.NewGuid(), Name = name, CanonicalName = $"{job.CanonicalName}/executions/{name}",
            Job = job.CanonicalName, JobKey = job.JobKey, State = ExecutionState.Succeeded,
        };
    }

    internal static async Task SeedPackagedAsync(IServiceProvider services) {
        var owner = new PackagedJob {
            Uid = Guid.NewGuid(), Name = "owner", CanonicalName = "jobs/owner", Subject = "jobs/subject",
            JobKey = SecurityProbeJob.Key, State = JobState.Active, Variables = new() { ["value"] = "seed" },
        };
        var subject = new PackagedJob {
            Uid = Guid.NewGuid(), Name = "subject", CanonicalName = "jobs/subject", State = JobState.Active,
        };
        var linked = new PackagedExecution {
            Uid = Guid.NewGuid(), Name = "linked", CanonicalName = "operations/linked", Job = "jobs/owner",
            Subject = "jobs/subject", State = ExecutionState.Succeeded, StartTime = Anchor, EndTime = Anchor,
        };
        var unrelated = new PackagedExecution {
            Uid = Guid.NewGuid(), Name = "unrelated", CanonicalName = "operations/unrelated", Job = "jobs/subject",
            State = ExecutionState.Succeeded, StartTime = Anchor, EndTime = Anchor,
        };
        await using var scope = services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<PackagedSchedulingDbContext>();
        database.Jobs.AddRange(owner, subject);
        database.Executions.AddRange(linked, unrelated);
        await database.SaveChangesAsync();
    }

    internal static async Task SeedRelationAsync(IServiceProvider services, LinqToDbSchedulingDatabase? native,
        SchemataJob job, SchemataJobExecution execution) {
        var other = Execution(Job());
        var padded = Execution(job);
        padded.Job += " ";
        var upper = Execution(job);
        upper.Job = upper.Job?.ToUpperInvariant();
        var unassociated = Execution(job);
        unassociated.Job = null;
        SchemataJobExecution[] rows = [execution, other, padded, upper, unassociated];

        if (native is not null) {
            await using var connection = native.Open();
            await connection.InsertAsync(job);
            foreach (var row in rows) await connection.InsertAsync(row);
            return;
        }

        using var scope = services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
        database.SchemataJobs.Add(job);
        database.SchemataJobExecutions.AddRange(rows);
        await database.SaveChangesAsync();
    }

    internal static SchemataJob Job() {
        var name = $"link-{Guid.NewGuid():n}";
        return new() {
            Uid           = Guid.NewGuid(),
            Name          = name,
            CanonicalName = $"jobs/{name}",
            Key           = name,
            JobKey        = "link-test",
            State         = JobState.Active,
            ScheduleType  = ScheduleType.OneTime,
            NextRunTime   = Anchor.AddDays(1),
        };
    }

    internal static SchemataJobExecution Execution(SchemataJob job) {
        var name = $"link-{Guid.NewGuid():n}";
        return new() {
            Uid           = Guid.NewGuid(),
            Name          = name,
            CanonicalName = $"operations/{name}",
            Job           = job.CanonicalName,
            Subject       = job.Subject,
            State         = ExecutionState.Succeeded,
            StartTime     = Anchor.AddMinutes(-1),
            EndTime       = Anchor,
        };
    }
}
