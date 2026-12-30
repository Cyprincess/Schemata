using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public sealed class SchedulingSubjectShould
{
    [Theory]
    [InlineData(null)]
    [InlineData("jobs/subject")]
    public async Task Schedule_And_Trigger_Preserve_Subject_In_Fresh_Persisted_Projection(string? subject) {
        var fixture = new SchedulingFixture();
        await fixture.InitializeAsync();
        try {
            var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
            var job = new SchemataJob {
                Name = "subject", JobKey = BlockingJob.Key, Subject = subject,
                State = JobState.Active, ScheduleType = ScheduleType.OneTime,
                NextRunTime = fixture.Clock.Now.AddHours(1), ArgsJson = "jobs/decoy",
                Variables = new() { ["subject"] = "jobs/decoy", ["tenant"] = "tenants/decoy" },
            };
            await scheduler.ScheduleAsync(job, CancellationToken.None);
            Assert.Equal(subject, (await fixture.JobAsync("subject"))?.Subject);
            using (var scope = fixture.Services.CreateScope()) {
                var rows = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
                var row = await rows.FirstOrDefaultAsync(query => query.Where(value => value.Job == job.CanonicalName), CancellationToken.None);
                Assert.NotNull(row);
                var operation = OperationMapper.FromExecution(row);
                Assert.Equal(job.CanonicalName, operation.Metadata?.Job);
                Assert.Equal(subject, operation.Metadata?.Subject);
            }
            var triggered = await scheduler.TriggerAsync<BlockingJob>(new() { Job = job.CanonicalName }, CancellationToken.None);
            using (var scope = fixture.Services.CreateScope()) {
                var rows = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
                var row = await rows.FirstOrDefaultAsync(query => query.Where(value => value.CanonicalName == triggered.CanonicalName), CancellationToken.None);
                Assert.NotNull(row);
                Assert.Equal(subject, OperationMapper.FromExecution(row).Metadata?.Subject);
            }
            job.Subject = subject is null ? "jobs/updated" : null;
            await scheduler.ScheduleAsync(job, CancellationToken.None);
            Assert.Equal(job.Subject, (await fixture.JobAsync("subject"))?.Subject);
        } finally {
            await fixture.DisposeAsync();
        }
    }
}
