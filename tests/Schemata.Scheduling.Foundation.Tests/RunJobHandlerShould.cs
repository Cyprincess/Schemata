using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Tests;

public sealed class RunJobHandlerShould
{
    [Fact]
    public async Task Run_Carries_Job_Identity_And_Variables_Into_The_Selected_Scheduler() {
        var job = new SchemataJob {
            CanonicalName = "jobs/sample",
            JobKey        = "sample-key",
            Subject       = "reports/daily",
            ArgsJson      = """{"count":3}""",
            Variables     = new() { ["region"] = "eu" },
        };
        var jobs = new Mock<IRepository<SchemataJob>>();
        jobs.Setup(r => r.FirstOrDefaultAsync(It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns(new ValueTask<SchemataJob?>(job));

        var registry = new Mock<IScheduledJobRegistry>();
        registry.Setup(r => r.Resolve("sample-key")).Returns(typeof(SampleJob));

        JobContext? captured = null;
        AdviceContext?                           parent   = null;
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        scheduler.Setup(e => e.TriggerAsync(
                           It.IsAny<JobContext>(),
                           It.IsAny<AdviceContext>(),
                           It.IsAny<CancellationToken>()))
                .Callback<JobContext, AdviceContext, CancellationToken>((request, ctx, _) => {
                    captured = request;
                    parent   = ctx;
                })
                .ReturnsAsync(new SchemataJobExecution {
                    Name          = "op-1",
                    CanonicalName = "operations/op-1",
                    Job           = job.CanonicalName,
                    Subject       = job.Subject,
                    State         = ExecutionState.Pending,
                });

        var services = WithRunnableJob(jobs.Object);
        var advice  = new AdviceContext(services);
        var handler = new RunJobHandler<SchemataJob, SchemataJobExecution>(scheduler.Object, services, registry.Object);

        var operation = await handler.HandleAsync(new() {
            CanonicalName = "jobs/sample",
            Variables     = new Dictionary<string, string?> { ["region"] = "us", ["from"] = "caller", ["From"] = "upper" },
        }, advice, CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Same(advice, parent);
        Assert.Equal("sample-key", captured.JobKey);
        Assert.Equal("jobs/sample", captured.Job);
        Assert.Equal("reports/daily", captured.Subject);
        var vars = captured.Variables.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Assert.Equal("""{"count":3}""", captured.ArgsJson);
        Assert.Equal("us", vars["region"]);
        Assert.Equal("eu", job.Variables!["region"]);
        Assert.Equal("caller", vars["from"]);
        Assert.Equal("upper", vars["From"]);
        Assert.Equal("operations/op-1", operation.CanonicalName);
        Assert.Equal("reports/daily", operation.Metadata?.Subject);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_Carries_Stored_Arguments_And_Variables_Into_The_Selected_Scheduler(bool withOverrides) {
        var job = new SchemataJob {
            CanonicalName = "jobs/sample",
            JobKey        = "sample-key",
            ArgsJson      = """{"count":3}""",
            Variables     = new Dictionary<string, string?> { ["tier"] = "gold", ["region"] = "eu" },
        };
        var jobs = new Mock<IRepository<SchemataJob>>();
        jobs.Setup(r => r.FirstOrDefaultAsync(It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .Returns(new ValueTask<SchemataJob?>(job));

        var registry = new Mock<IScheduledJobRegistry>();
        registry.Setup(r => r.Resolve("sample-key")).Returns(typeof(SampleJob));

        JobContext? captured = null;
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        scheduler.Setup(e => e.TriggerAsync(
                           It.IsAny<JobContext>(),
                           It.IsAny<AdviceContext>(),
                           It.IsAny<CancellationToken>()))
                .Callback<JobContext, AdviceContext, CancellationToken>((request, _, _) => captured = request)
                .ReturnsAsync(new SchemataJobExecution { Job = job.CanonicalName, State = ExecutionState.Pending });

        var services = WithRunnableJob(jobs.Object);
        var advice  = new AdviceContext(services);
        var handler = new RunJobHandler<SchemataJob, SchemataJobExecution>(scheduler.Object, services, registry.Object);

        await handler.HandleAsync(new() {
            CanonicalName = "jobs/sample",
            Variables     = withOverrides ? new Dictionary<string, string?> { ["region"] = "us" } : null,
        }, advice, CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal("""{"count":3}""", captured.ArgsJson);
        var vars = captured.Variables.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Assert.Equal("gold", vars["tier"]);
        Assert.Equal(withOverrides ? "us" : "eu", vars["region"]);
    }

    [Fact]
    public async Task Run_Rejects_Stored_Job_Without_Canonical_Identity() {
        var jobs = new Mock<IRepository<SchemataJob>>();
        jobs.Setup(r => r.FirstOrDefaultAsync(It.IsAny<Func<IQueryable<SchemataJob>, IQueryable<SchemataJob>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
            .ReturnsAsync(new SchemataJob { Name = "sample", JobKey = "sample-key" });
        var services = WithRunnableJob(jobs.Object);
        var registry = new Mock<IScheduledJobRegistry>();
        registry.Setup(r => r.Resolve("sample-key")).Returns(typeof(SampleJob));
        var advice   = new AdviceContext(services);
        var scheduler = new Mock<IScheduler<SchemataJob, SchemataJobExecution>>(MockBehavior.Strict);
        var handler  = new RunJobHandler<SchemataJob, SchemataJobExecution>(scheduler.Object, services, registry.Object);
        await Assert.ThrowsAsync<FailedPreconditionException>(() =>
            handler.HandleAsync(new() { CanonicalName = "sample" }, advice));
        scheduler.VerifyNoOtherCalls();
    }

    private static IServiceProvider WithRunnableJob(IRepository<SchemataJob> jobs) {
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        services.Setup(provider => provider.GetService(typeof(IRepository<SchemataJob>))).Returns(jobs);
        services.Setup(provider => provider.GetService(typeof(SampleJob))).Returns(new SampleJob());
        return services.Object;
    }

    private sealed class SampleJob : IScheduledJob
    {
        public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) => Task.CompletedTask;
    }
}
