using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Resource.Grpc;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Integration.Tests.Fixtures;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Transport.Grpc;
using Xunit;

namespace Schemata.Scheduling.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public sealed class SchedulingManagementSecurityShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scheduling_Selection_Protects_Management_And_Filters_Lists(bool grpc) {
        using var host = new SecurityHost();
        using var client = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(client.BaseAddress!, new() { HttpClient = client });
        var model = host.Services.GetRequiredService<ResourceGrpcModel>().Model;
        var job = Job("hidden-job");
        var otherJob = Job("visible-job");
        var pending = Execution("hidden-pending", ExecutionState.Pending);
        var terminal = Execution("hidden-terminal", ExecutionState.Succeeded);
        var visible = Execution("visible-terminal", ExecutionState.Succeeded);
        using (var scope = host.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
            db.SchemataJobs.AddRange(job, otherJob);
            db.SchemataJobExecutions.AddRange(pending, terminal, visible);
            await db.SaveChangesAsync();
        }

        foreach (var (caller, status) in new[] {
                     ((string?)null, HttpStatusCode.Unauthorized),
                     ("no-permission", HttpStatusCode.Forbidden),
                     ("filtered", HttpStatusCode.NotFound),
                 }) {
            await Call<SchemataJob, GetRequest, SchemataJob>(HttpMethod.Get, job.CanonicalName!, "GetJob", new() { CanonicalName = job.CanonicalName }, caller, status);
            await Call<SchemataJob, RunJobRequest, Operation>(HttpMethod.Post, $"{job.CanonicalName}:run", "RunJob", new() { CanonicalName = job.CanonicalName }, caller, status);
            await Call<SchemataJob, DeleteRequest, Empty>(HttpMethod.Delete, job.CanonicalName!, "DeleteJob", new() { CanonicalName = job.CanonicalName }, caller, status);
            await Call<SchemataJobExecution, GetRequest, Operation>(HttpMethod.Get, terminal.CanonicalName!, "GetOperation", new() { CanonicalName = terminal.CanonicalName }, caller, status);
            await Call<SchemataJobExecution, WaitOperationRequest, Operation>(HttpMethod.Post, $"{terminal.CanonicalName}:wait", "WaitOperation", new() { CanonicalName = terminal.CanonicalName }, caller, status);
            await Call<SchemataJobExecution, CancelOperationRequest, Operation>(HttpMethod.Post, $"{pending.CanonicalName}:cancel", "CancelOperation", new() { CanonicalName = pending.CanonicalName }, caller, status);
            await Call<SchemataJobExecution, DeleteRequest, Operation>(HttpMethod.Delete, terminal.CanonicalName!, "DeleteOperation", new() { CanonicalName = terminal.CanonicalName }, caller, status);

            var listStatus = caller == "filtered" ? HttpStatusCode.OK : status;
            var jobs = await Call<SchemataJob, ListRequest, ListResultBase<SchemataJob, SchemataJob>>(HttpMethod.Get, "jobs", "ListJobs", new(), caller, listStatus);
            var executions = await Call<SchemataJobExecution, ListRequest, ListResultBase<SchemataJobExecution, Operation>>(HttpMethod.Get, "operations", "ListOperations", new(), caller, listStatus);
            if (caller == "filtered") {
                Assert.Equal(otherJob.CanonicalName, Address(Assert.Single(jobs!.Entities!)));
                Assert.Equal(visible.CanonicalName, Address(Assert.Single(executions!.Entities!)));
            }
        }

        using (var scope = host.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
            Assert.True(await db.SchemataJobs.AnyAsync(row => row.Uid == job.Uid));
            Assert.False(await db.SchemataJobExecutions.AnyAsync(row => row.Job == job.CanonicalName));
            Assert.Equal(ExecutionState.Pending, (await db.SchemataJobExecutions.SingleAsync(row => row.Uid == pending.Uid)).State);
            Assert.Null((await db.SchemataJobExecutions.SingleAsync(row => row.Uid == terminal.Uid)).DeleteTime);
        }

        const string authorized = "authorized";
        var readJob = await Call<SchemataJob, GetRequest, SchemataJob>(HttpMethod.Get, job.CanonicalName!, "GetJob", new() { CanonicalName = job.CanonicalName }, authorized);
        Assert.Equal(job.CanonicalName, Address(readJob!));
        var listedJobs = await Call<SchemataJob, ListRequest, ListResultBase<SchemataJob, SchemataJob>>(HttpMethod.Get, "jobs", "ListJobs", new(), authorized);
        Assert.Equal(["jobs/hidden-job", "jobs/visible-job"], listedJobs!.Entities!.Select(Address).OrderBy(name => name, StringComparer.Ordinal));
        var listedExecutions = await Call<SchemataJobExecution, ListRequest, ListResultBase<SchemataJobExecution, Operation>>(HttpMethod.Get, "operations", "ListOperations", new(), authorized);
        Assert.Equal(["operations/hidden-pending", "operations/hidden-terminal", "operations/visible-terminal"],
            listedExecutions!.Entities!.Select(Address).OrderBy(name => name, StringComparer.Ordinal));
        var read = await Call<SchemataJobExecution, GetRequest, Operation>(HttpMethod.Get, terminal.CanonicalName!, "GetOperation", new() { CanonicalName = terminal.CanonicalName }, authorized);
        Assert.Equal(terminal.CanonicalName, Address(read!));
        var waited = await Call<SchemataJobExecution, WaitOperationRequest, Operation>(HttpMethod.Post, $"{terminal.CanonicalName}:wait", "WaitOperation", new() { CanonicalName = terminal.CanonicalName }, authorized);
        Assert.Equal(terminal.CanonicalName, Address(waited!));
        Assert.True(waited!.Done);
        var cancelled = await Call<SchemataJobExecution, CancelOperationRequest, Operation>(HttpMethod.Post, $"{pending.CanonicalName}:cancel", "CancelOperation", new() { CanonicalName = pending.CanonicalName }, authorized);
        Assert.Equal(pending.CanonicalName, Address(cancelled!));
        Assert.Equal(1, cancelled!.Error?.Code);
        await Call<SchemataJobExecution, DeleteRequest, Operation>(HttpMethod.Delete, terminal.CanonicalName!, "DeleteOperation", new() { CanonicalName = terminal.CanonicalName }, authorized);
        await Call<SchemataJob, DeleteRequest, Empty>(HttpMethod.Delete, otherJob.CanonicalName!, "DeleteJob", new() { CanonicalName = otherJob.CanonicalName }, authorized, HttpStatusCode.NoContent);
        var run = await Call<SchemataJob, RunJobRequest, Operation>(HttpMethod.Post, $"{job.CanonicalName}:run", "RunJob",
            new() { CanonicalName = job.CanonicalName, Variables = new() { ["value"] = "override" } }, authorized);
        Assert.Equal(job.CanonicalName, run!.Metadata?.Job);
        var runName = Address(run);
        var completed = await Call<SchemataJobExecution, WaitOperationRequest, Operation>(HttpMethod.Post, $"{runName}:wait", "WaitOperation", new() { CanonicalName = runName, Timeout = TimeSpan.FromSeconds(10) }, authorized);
        AssertOutput(completed!, "override");
        using (var scope = host.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
            Assert.Equal(ExecutionState.Cancelled, (await db.SchemataJobExecutions.SingleAsync(row => row.Uid == pending.Uid)).State);
            Assert.NotNull((await db.SchemataJobExecutions.IgnoreQueryFilters().SingleAsync(row => row.Uid == terminal.Uid)).DeleteTime);
            Assert.False(await db.SchemataJobs.AnyAsync(row => row.Uid == otherJob.Uid));
            Assert.Equal("original", (await db.SchemataJobs.SingleAsync(row => row.Uid == job.Uid)).Variables!["value"]);
        }

        async Task<TResponse?> Call<TEntity, TRequest, TResponse>(
            HttpMethod verb, string path, string rpc, TRequest input, string? caller, HttpStatusCode expected = HttpStatusCode.OK)
            where TEntity : class where TRequest : class where TResponse : class {
            if (grpc) {
                var method = new Method<TRequest, TResponse>(MethodType.Unary, GrpcResourceNaming.ServiceFullName(typeof(TEntity)), rpc,
                    GrpcMarshallers.Create<TRequest>(model), GrpcMarshallers.Create<TResponse>(model));
                var metadata = new Metadata();
                if (caller is not null) metadata.Add(SchedulingAuthentication.CallerHeader, caller);
                using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(headers: metadata), input);
                if (expected is HttpStatusCode.OK or HttpStatusCode.NoContent) return await call.ResponseAsync;

                var error = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
                Assert.Equal(expected switch {
                    HttpStatusCode.Unauthorized => StatusCode.Unauthenticated,
                    HttpStatusCode.Forbidden => StatusCode.PermissionDenied,
                    HttpStatusCode.NotFound => StatusCode.NotFound,
                    _ => throw new ArgumentOutOfRangeException(nameof(expected)),
                }, error.StatusCode);
                return null;
            }

            using var request = new HttpRequestMessage(verb, $"/v1/{path}");
            if (caller is not null) request.Headers.Add(SchedulingAuthentication.CallerHeader, caller);
            if (verb == HttpMethod.Post) request.Content = JsonContent.Create(input, options: SchemataJson.Default);
            using var response = await client.SendAsync(request);
            Assert.Equal(expected, response.StatusCode);
            if (expected != HttpStatusCode.OK) return null;

            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (input is ListRequest) {
                return typeof(TEntity) == typeof(SchemataJob)
                    ? new ListResultBase<SchemataJob, SchemataJob> { Entities = body.RootElement.GetProperty("jobs").Deserialize<SchemataJob[]>(SchemataJson.Default) } as TResponse
                    : new ListResultBase<SchemataJobExecution, Operation> { Entities = body.RootElement.GetProperty("operations").Deserialize<Operation[]>(SchemataJson.Default) } as TResponse;
            }
            return body.RootElement.Deserialize<TResponse>(SchemataJson.Default);
        }
    }

    [Fact]
    public async Task Automatic_Schedule_Fires_Without_A_Caller_Under_Management_Authorization() {
        using var host = new SecurityHost();
        var scheduler = host.Services.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var job = Job("automatic");
        ScheduleDefinitionMapper.ApplyToJob(new OneTimeSchedule(DateTime.UtcNow), job);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await scheduler.ScheduleAsync(job, deadline.Token);

        var operations = host.Services.GetRequiredService<IOperationService>();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
        var execution = await db.SchemataJobExecutions.SingleAsync(row => row.Job == job.CanonicalName, deadline.Token);
        var result = await operations.WaitAsync(execution.CanonicalName!, deadline.Token);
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

    private static SchemataJob Job(string name) => new() {
        Uid = Guid.NewGuid(), Name = name, CanonicalName = $"jobs/{name}", State = JobState.Active,
        JobKey = SecurityProbeJob.Key, Variables = new() { ["value"] = "original" },
    };

    private static SchemataJobExecution Execution(string name, ExecutionState state) => new() {
        Uid = Guid.NewGuid(), Name = name, CanonicalName = $"operations/{name}", State = state,
        StartTime = DateTime.UtcNow.AddHours(1), Method = "security-test",
    };

    private sealed class SecurityHost : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) {
            builder.UseEnvironment("Testing");
            builder.UseContentRoot(Path.GetDirectoryName(typeof(Program).Assembly.Location)!);
            builder.UseSetting("SchedulingSecurity", "true");
        }
    }
}
