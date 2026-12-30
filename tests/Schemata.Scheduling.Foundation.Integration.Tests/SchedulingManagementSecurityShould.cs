using System;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Tests.SchedulingTransport;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public sealed class SchedulingManagementSecurityShould
{
    [Theory]
    [InlineData(SchedulingDispatchMode.Default)]
    [InlineData(SchedulingDispatchMode.RabbitMqAfter)]
    public async Task Run_Admits_Only_A_Visible_Authorized_Job_And_Overrides_Only_The_Execution(SchedulingDispatchMode mode) {
        var host = new SchedulingDispatchFactory(mode);
        await host.RunAsync(async ct => {
            var (job, _, _, _, _) = await SchedulingManagementSeed.SeedPolicyAsync(host.ExecutionServices, ct);
            var name = Assert.IsType<string>(job.CanonicalName);
            await using var scope = host.Services.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

            await Assert.ThrowsAsync<UnauthenticatedException>(() => RunAsync(null));
            await Assert.ThrowsAsync<PermissionDeniedException>(() => RunAsync(Principal("no-permission", false)));
            await Assert.ThrowsAsync<NotFoundException>(() => RunAsync(Principal("filtered", true)));
            await using (var read = host.ExecutionServices.CreateAsyncScope()) {
                var db = read.ServiceProvider.GetRequiredService<SchedulingDbContext>();
                Assert.False(await db.SchemataJobExecutions.AnyAsync(row => row.Job == name, ct));
            }

            var principal = Principal("authorized", true);
            var run = await RunAsync(principal);
            Assert.Equal(name, run.Metadata?.Job);
            var operationName = Address(run);
            var completed = await dispatcher.SendAsync<ResourceMethodRequest<SchemataJobExecution, WaitOperationRequest, Operation>, Operation>(
                new("wait", operationName, new() { CanonicalName = operationName, Timeout = TimeSpan.FromSeconds(10) }, principal), ct);
            Assert.Equal(operationName, Address(completed));
            AssertOutput(completed, "override");

            await using var verification = host.ExecutionServices.CreateAsyncScope();
            var persisted = verification.ServiceProvider.GetRequiredService<SchedulingDbContext>();
            var executed = await persisted.SchemataJobExecutions.SingleAsync(row => row.Job == name, ct);
            Assert.Equal(operationName, executed.CanonicalName);
            Assert.Equal(ExecutionState.Succeeded, executed.State);
            Assert.Equal("original", (await persisted.SchemataJobs.SingleAsync(row => row.Uid == job.Uid, ct)).Variables!["value"]);

            Task<Operation> RunAsync(ClaimsPrincipal? caller) =>
                dispatcher.SendAsync<ResourceMethodRequest<SchemataJob, RunJobRequest, Operation>, Operation>(
                    new("run", name, new() { CanonicalName = name, Variables = new() { ["value"] = "override" } }, caller), ct);
        });

        static ClaimsPrincipal Principal(string name, bool permit) {
            var identity = new ClaimsIdentity([new(ClaimTypes.Name, name)], SchedulingAuthentication.SchemeName);
            if (permit) {
                identity.AddClaim(new(SchedulingAuthentication.PermissionClaim, "schemata-job.*"));
                identity.AddClaim(new(SchedulingAuthentication.PermissionClaim, "schemata-job-execution.*"));
            }
            return new(identity);
        }
    }

    [Theory]
    [InlineData(SchedulingDispatchMode.Default)]
    [InlineData(SchedulingDispatchMode.RabbitMqAfter)]
    public async Task Get_List_And_Wait_Preserve_Operation_Output(SchedulingDispatchMode mode) {
        var host = new SchedulingDispatchFactory(mode);
        await host.RunAsync(async ct => {
            var rows = await SchedulingManagementSeed.SeedOutputAsync(host.ExecutionServices, ct);
            var identity = new ClaimsIdentity([new(ClaimTypes.Name, "authorized"),
                new(SchedulingAuthentication.PermissionClaim, "schemata-job-execution.*")], SchedulingAuthentication.SchemeName);
            var principal = new ClaimsPrincipal(identity);
            await using var caller = host.Services.CreateAsyncScope();
            var dispatcher = caller.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var list = await dispatcher.SendAsync<ListResourceQueryRequest<SchemataJobExecution, Operation>, ListResultBase<SchemataJobExecution, Operation>>(new(new(), principal), ct);
            var entries = list.Entities;
            Assert.NotNull(entries);
            Assert.Equal(rows.Length, entries.Count);
            foreach (var row in rows) {
                var name = row.CanonicalName!;
                var read = await dispatcher.SendAsync<GetResourceQueryRequest<SchemataJobExecution, Operation>, GetResultBase<Operation>>(new(new() { CanonicalName = name }, principal), ct);
                var waited = await dispatcher.SendAsync<ResourceMethodRequest<SchemataJobExecution, WaitOperationRequest, Operation>, Operation>(
                    new("wait", name, new() { CanonicalName = name }, principal), ct);
                AssertText(Assert.IsType<Operation>(read.Detail), row);
                AssertText(Assert.Single(entries, item => Address(item) == name), row);
                AssertText(waited, row);
            }
        });
    }

    private static void AssertText(Operation operation, SchemataJobExecution row) {
        Assert.Equal(row.CanonicalName, Address(operation));
        Assert.Equal(row.Output, Assert.IsType<OperationResponse>(operation.Response).Output);
    }

    [Fact]
    public async Task Automatic_Schedule_Fires_Without_A_Caller_Under_Management_Authorization() {
        await using var host = new SchedulingDispatchFactory();
        var scheduler = host.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var job = SchedulingManagementSeed.Job("automatic");
        ScheduleDefinitionMapper.ApplyToJob(new OneTimeSchedule(DateTime.UtcNow), job);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await scheduler.ScheduleAsync(job, deadline.Token);

        var operations = host.Services.GetRequiredService<IOperationService>();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
        var execution = await db.SchemataJobExecutions.SingleAsync(row => row.Job == job.CanonicalName, deadline.Token);
        var result = await operations.WaitAsync(execution.CanonicalName!, deadline.Token);
        Assert.Equal(execution.CanonicalName, Address(result));
        AssertOutput(result, "original");
    }

    private static string Address(ICanonicalName resource) => resource.CanonicalName ?? resource.Name ?? throw new InvalidOperationException("Missing resource address.");

    private static void AssertOutput(Operation operation, string value) {
        Assert.True(operation.Done);
        Assert.Null(operation.Error);
        var payload = operation.Response?.Output;
        Assert.NotNull(payload);
        using var output = JsonDocument.Parse(payload);
        Assert.Equal(value, output.RootElement.GetProperty("value").GetString());
        Assert.Equal(JsonValueKind.Null, output.RootElement.GetProperty("caller").ValueKind);
    }

}
