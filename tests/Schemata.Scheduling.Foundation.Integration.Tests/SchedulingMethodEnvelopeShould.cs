using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Entity.Repository;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Scheduling.Foundation.Builders;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public sealed class SchedulingMethodEnvelopeShould
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Run_Enforces_The_Enabled_Stages_Before_Creating_An_Execution(bool authentication, bool authorization) {
        await using var fixture = new SchedulingFixture(configure: services => ConfigureSecurity(services, authentication, authorization));
        await fixture.InitializeAsync();
        var job = new SchemataJob { Name = "sample", JobKey = BlockingJob.Key, State = JobState.Paused };
        await using var scope = fixture.Services.CreateAsyncScope();
        var jobs = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJob>>();
        await jobs.AddAsync(job);
        await jobs.CommitAsync();
        var name = Assert.IsType<string>(job.CanonicalName);
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var unprivileged = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var privileged = new ClaimsPrincipal(new ClaimsIdentity([new Claim("role", "schemata-job.run")], "test"));

        if (authentication) {
            await Assert.ThrowsAsync<UnauthenticatedException>(() => RunAsync(null));
        } else {
            await Assert.ThrowsAsync<PermissionDeniedException>(() => RunAsync(null));
        }
        if (authorization) {
            var denial = await Assert.ThrowsAsync<PermissionDeniedException>(() => RunAsync(unprivileged));
            var target = Assert.Single(denial.Details!.OfType<ResourceInfoDetail>());
            Assert.Equal("Job", target.ResourceType);
            Assert.Equal(name, target.ResourceName);
            Assert.Contains("schemata-job.run", target.Description);
        }
        Assert.Empty(await ExecutionsAsync());
        var run = await RunAsync(authorization ? privileged : unprivileged);
        Assert.False(run.Done);
        Assert.Equal(name, run.Metadata?.Job);
        var execution = Assert.Single(await ExecutionsAsync());
        Assert.Equal(run.CanonicalName, execution.CanonicalName);
        Assert.Equal(ExecutionState.Pending, execution.State);

        Task<Operation> RunAsync(ClaimsPrincipal? caller) =>
            dispatcher.SendAsync<ResourceMethodRequest<SchemataJob, RunJobRequest, Operation>, Operation>(
                new("run", name, new() { CanonicalName = name }, caller), CancellationToken.None);

        async Task<SchemataJobExecution[]> ExecutionsAsync() {
            await using var read = fixture.Services.CreateAsyncScope();
            var db = read.ServiceProvider.GetRequiredService<SchedulingDbContext>();
            return await db.SchemataJobExecutions.Where(row => row.Job == name).ToArrayAsync();
        }
    }

    [Fact]
    public async Task Trigger_Facade_Uses_The_Command_Pipeline_Without_A_Management_Caller() {
        var run = new Mock<IRequestPipelineAdvisor<ResourceMethodRequest<SchemataJob, RunJobRequest, Operation>, Operation>>(MockBehavior.Strict);
        var wrappedTrigger = new Mock<IRequestPipelineAdvisor<ResourceMethodRequest<SchemataJob, TriggerJobRequest<SchemataJobExecution>, SchemataJobExecution>, SchemataJobExecution>>(MockBehavior.Strict);
        var command = new Mock<IRequestPipelineAdvisor<TriggerJobRequest<SchemataJobExecution>, SchemataJobExecution>>();
        command.Setup(advisor => advisor.AdviseAsync(It.IsAny<Schemata.Abstractions.Advisors.AdviceContext>(),
                It.IsAny<TriggerJobRequest<SchemataJobExecution>>(), It.IsAny<RequestHandlerContinuation<SchemataJobExecution>>(), It.IsAny<CancellationToken>()))
            .Returns((Schemata.Abstractions.Advisors.AdviceContext _, TriggerJobRequest<SchemataJobExecution> _,
                RequestHandlerContinuation<SchemataJobExecution> next, CancellationToken ct) => next(ct));
        await using var fixture = new SchedulingFixture(configure: services => {
            ConfigureSecurity(services, authentication: true, authorization: true);
            services.AddSingleton(run.Object).AddSingleton(wrappedTrigger.Object).AddSingleton(command.Object);
        });
        await fixture.InitializeAsync();
        var scheduler = fixture.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();

        var execution = await scheduler.TriggerAsync<BlockingJob>(new() { Job = "sample" }, CancellationToken.None);

        Assert.Equal("sample", execution.Job);
        Assert.Equal(ExecutionState.Pending, execution.State);
        await using var read = fixture.Services.CreateAsyncScope();
        var db = read.ServiceProvider.GetRequiredService<SchedulingDbContext>();
        var saved = await db.SchemataJobExecutions.SingleAsync(row => row.Uid == execution.Uid);
        Assert.Equal("sample", saved.Job);
        Assert.Equal(ExecutionState.Pending, saved.State);
        command.Verify(advisor => advisor.AdviseAsync(It.IsAny<Schemata.Abstractions.Advisors.AdviceContext>(),
            It.Is<TriggerJobRequest<SchemataJobExecution>>(request => request.Input.Job == "sample"),
            It.IsAny<RequestHandlerContinuation<SchemataJobExecution>>(), It.IsAny<CancellationToken>()), Times.Once);
        run.VerifyNoOtherCalls();
        wrappedTrigger.VerifyNoOtherCalls();
    }

    private static void ConfigureSecurity(IServiceCollection services, bool authentication, bool authorization) {
        services.Configure<SchemataSecurityOptions>(_ => { });
        services.AddScoped<IPermissionResolver, DefaultPermissionResolver>();
        services.AddScoped<IPermissionMatcher, DefaultPermissionMatcher>();
        services.AddScoped<IRequestHandler<RunJobRequest, Operation>, RunJobHandler<SchemataJob, SchemataJobExecution>>();
        services.AddScoped<IRequestHandler<ResourceMethodRequest<SchemataJob, RunJobRequest, Operation>, Operation>,
            ResourceMethodForwardHandler<SchemataJob, RunJobRequest, Operation>>();
        var scheduling = new SchedulingBuilder<SchemataJob, SchemataJobExecution>(new(), services);
        if (authentication) scheduling.WithAuthentication();
        if (authorization) scheduling.WithAuthorization();
    }
}
