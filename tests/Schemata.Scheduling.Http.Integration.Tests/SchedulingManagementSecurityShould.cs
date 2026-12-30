using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Tests.SchedulingTransport;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Http.Integration.Tests;

public sealed class SchedulingManagementSecurityShould
{
    [Theory]
    [InlineData(SchedulingDispatchMode.Default, false)]
    [InlineData(SchedulingDispatchMode.RabbitMqAfter, false)]
    [InlineData(SchedulingDispatchMode.Default, true)]
    [InlineData(SchedulingDispatchMode.RabbitMqAfter, true)]
    public async Task Scheduling_Selection_Protects_Management_And_Filters_Lists(SchedulingDispatchMode dispatchMode, bool mapBothTransports) {
        var host = new SchedulingDispatchFactory(dispatchMode, mapBothTransports);
        await host.RunAsync(async ct => {
            using var client = host.CreateClient(new() { BaseAddress = new("http://localhost") });
            var (job, otherJob, pending, terminal, visible) = await SchedulingManagementSeed.SeedPolicyAsync(host.ExecutionServices, ct);

            foreach (var (caller, status) in new[] {
                         ((string?)null, HttpStatusCode.Unauthorized),
                         ("no-permission", HttpStatusCode.Forbidden),
                         ("filtered", HttpStatusCode.NotFound),
                     }) {
                await Call<SchemataJob, GetRequest, SchemataJob>(HttpMethod.Get, job.CanonicalName!, new() { CanonicalName = job.CanonicalName }, caller, status);
                await Call<SchemataJob, RunJobRequest, Operation>(HttpMethod.Post, $"{job.CanonicalName}:run", new() { CanonicalName = job.CanonicalName }, caller, status);
                await Call<SchemataJob, DeleteRequest, object>(HttpMethod.Delete, job.CanonicalName!, new() { CanonicalName = job.CanonicalName }, caller, status);
                await Call<SchemataJobExecution, GetRequest, Operation>(HttpMethod.Get, terminal.CanonicalName!, new() { CanonicalName = terminal.CanonicalName }, caller, status);
                await Call<SchemataJobExecution, WaitOperationRequest, Operation>(HttpMethod.Post, $"{terminal.CanonicalName}:wait", new() { CanonicalName = terminal.CanonicalName }, caller, status);
                await Call<SchemataJobExecution, CancelOperationRequest, Operation>(HttpMethod.Post, $"{pending.CanonicalName}:cancel", new() { CanonicalName = pending.CanonicalName }, caller, status);
                await Call<SchemataJobExecution, DeleteRequest, Operation>(HttpMethod.Delete, terminal.CanonicalName!, new() { CanonicalName = terminal.CanonicalName }, caller, status);

                var listStatus = caller == "filtered" ? HttpStatusCode.OK : status;
                var jobs = await Call<SchemataJob, ListRequest, ListResultBase<SchemataJob, SchemataJob>>(HttpMethod.Get, "jobs", new(), caller, listStatus);
                var executions = await Call<SchemataJobExecution, ListRequest, ListResultBase<SchemataJobExecution, Operation>>(HttpMethod.Get, "operations", new(), caller, listStatus);
                if (caller == "filtered") {
                    Assert.Equal(otherJob.CanonicalName, Address(Assert.Single(jobs!.Entities!)));
                    Assert.Equal(visible.CanonicalName, Address(Assert.Single(executions!.Entities!)));
                }
            }

            using (var scope = host.ExecutionServices.CreateScope()) {
                var db = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
                Assert.True(await db.SchemataJobs.AnyAsync(row => row.Uid == job.Uid));
                Assert.False(await db.SchemataJobExecutions.AnyAsync(row => row.Job == job.CanonicalName));
                Assert.Equal(ExecutionState.Pending, (await db.SchemataJobExecutions.SingleAsync(row => row.Uid == pending.Uid)).State);
                Assert.Null((await db.SchemataJobExecutions.SingleAsync(row => row.Uid == terminal.Uid)).DeleteTime);
            }

            const string authorized = "authorized";
            await Call<SchemataJobExecution, Operation, Operation>(HttpMethod.Post, "operations",
                new() { Name = "forbidden-create" }, authorized,
                mapBothTransports ? HttpStatusCode.NotFound : HttpStatusCode.MethodNotAllowed);
            await Call<SchemataJobExecution, Operation, Operation>(HttpMethod.Patch, terminal.CanonicalName!,
                new() { CanonicalName = terminal.CanonicalName }, authorized, HttpStatusCode.MethodNotAllowed);
            var readJob = await Call<SchemataJob, GetRequest, SchemataJob>(HttpMethod.Get, job.CanonicalName!, new() { CanonicalName = job.CanonicalName }, authorized);
            Assert.Equal(job.CanonicalName, Address(readJob!));
            var listedJobs = await Call<SchemataJob, ListRequest, ListResultBase<SchemataJob, SchemataJob>>(HttpMethod.Get, "jobs", new(), authorized);
            Assert.Equal(["jobs/hidden-job", "jobs/visible-job"], listedJobs!.Entities!.Select(Address).OrderBy(name => name, StringComparer.Ordinal));
            var listedExecutions = await Call<SchemataJobExecution, ListRequest, ListResultBase<SchemataJobExecution, Operation>>(HttpMethod.Get, "operations", new(), authorized);
            Assert.Equal(["operations/hidden-pending", "operations/hidden-terminal", "operations/visible-terminal"],
                listedExecutions!.Entities!.Select(Address).OrderBy(name => name, StringComparer.Ordinal));
            var read = await Call<SchemataJobExecution, GetRequest, Operation>(HttpMethod.Get, terminal.CanonicalName!, new() { CanonicalName = terminal.CanonicalName }, authorized);
            Assert.Equal(terminal.CanonicalName, Address(read!));
            var waited = await Call<SchemataJobExecution, WaitOperationRequest, Operation>(HttpMethod.Post, $"{terminal.CanonicalName}:wait", new() { CanonicalName = terminal.CanonicalName }, authorized);
            Assert.Equal(terminal.CanonicalName, Address(waited!));
            Assert.True(waited!.Done);
            var cancelled = await Call<SchemataJobExecution, CancelOperationRequest, Operation>(HttpMethod.Post, $"{pending.CanonicalName}:cancel", new() { CanonicalName = pending.CanonicalName }, authorized);
            Assert.Equal(pending.CanonicalName, Address(cancelled!));
            Assert.Equal(1, cancelled!.Error?.Code);
            await Call<SchemataJobExecution, DeleteRequest, Operation>(HttpMethod.Delete, terminal.CanonicalName!, new() { CanonicalName = terminal.CanonicalName }, authorized);
            await Call<SchemataJob, DeleteRequest, object>(HttpMethod.Delete, otherJob.CanonicalName!, new() { CanonicalName = otherJob.CanonicalName }, authorized, HttpStatusCode.NoContent);
            var run = await Call<SchemataJob, RunJobRequest, Operation>(HttpMethod.Post, $"{job.CanonicalName}:run",
                new() { CanonicalName = job.CanonicalName, Variables = new() { ["value"] = "override" } }, authorized);
            Assert.Equal(job.CanonicalName, run!.Metadata?.Job);
            var runName = Address(run);
            var completed = await Call<SchemataJobExecution, WaitOperationRequest, Operation>(HttpMethod.Post, $"{runName}:wait", new() { CanonicalName = runName, Timeout = TimeSpan.FromSeconds(10) }, authorized);
            Assert.Equal(runName, Address(completed!));
            Assert.True(completed!.Done);
            Assert.Null(completed.Error);
            var output = Assert.IsType<string>(completed.Response?.Output);
            using var payload = JsonDocument.Parse(output);
            Assert.Equal("override", payload.RootElement.GetProperty("value").GetString());
            Assert.Equal(JsonValueKind.Null, payload.RootElement.GetProperty("caller").ValueKind);
            using (var scope = host.ExecutionServices.CreateScope()) {
                var db = scope.ServiceProvider.GetRequiredService<SchedulingDbContext>();
                Assert.Equal(ExecutionState.Cancelled, (await db.SchemataJobExecutions.SingleAsync(row => row.Uid == pending.Uid)).State);
                Assert.NotNull((await db.SchemataJobExecutions.IgnoreQueryFilters().SingleAsync(row => row.Uid == terminal.Uid)).DeleteTime);
                Assert.False(await db.SchemataJobs.AnyAsync(row => row.Uid == otherJob.Uid));
                var stored = await db.SchemataJobs.SingleAsync(row => row.Uid == job.Uid, ct);
                Assert.Equal("original", stored.Variables!["value"]);
            }

            if (dispatchMode == SchedulingDispatchMode.RabbitMqAfter) {
                var broker = Assert.IsType<BrokerPair>(host.Broker);
                var requests = broker.Requests;
                Assert.NotEmpty(requests);
                foreach (var request in requests) {
                    Assert.Equal(request.DeliveryTag, await broker.WaitForAckAsync(request.DeliveryTag, BrokerPair.Timeout, ct));
                }
            }

            async Task<TResponse?> Call<TEntity, TRequest, TResponse>(
                HttpMethod verb, string path, TRequest input, string? caller, HttpStatusCode expected = HttpStatusCode.OK)
                where TEntity : class where TRequest : class where TResponse : class {
                using var request = new HttpRequestMessage(verb, $"/v1/{path}");
                if (caller is not null) request.Headers.Add(SchedulingAuthentication.CallerHeader, caller);
                if (verb == HttpMethod.Post || verb == HttpMethod.Patch) request.Content = JsonContent.Create(input, options: SchemataJson.Default);
                using var response = await client.SendAsync(request, ct);
                Assert.Equal(expected, response.StatusCode);
                if (expected != HttpStatusCode.OK) return null;

                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (input is ListRequest) {
                    return typeof(TEntity) == typeof(SchemataJob)
                        ? new ListResultBase<SchemataJob, SchemataJob> { Entities = body.RootElement.GetProperty("jobs").Deserialize<SchemataJob[]>(SchemataJson.Default) } as TResponse
                        : new ListResultBase<SchemataJobExecution, Operation> { Entities = body.RootElement.GetProperty("operations").Deserialize<Operation[]>(SchemataJson.Default) } as TResponse;
                }
                return body.RootElement.Deserialize<TResponse>(SchemataJson.Default);
            }
        });
    }

    [Theory]
    [InlineData(SchedulingDispatchMode.Default)]
    [InlineData(SchedulingDispatchMode.RabbitMqAfter)]
    public async Task Get_List_And_Wait_Preserve_Operation_Output(SchedulingDispatchMode mode) {
        var host = new SchedulingDispatchFactory(mode);
        await host.RunAsync(async ct => {
            var rows = await SchedulingManagementSeed.SeedOutputAsync(host.ExecutionServices, ct);
            using var client = host.CreateClient();
            var list = (await ReadAsync(HttpMethod.Get, "/v1/operations")).GetProperty("operations");
            Assert.Equal(rows.Length, list.GetArrayLength());
            foreach (var row in rows) {
                var name = row.CanonicalName!;
                AssertOutput(await ReadAsync(HttpMethod.Get, $"/v1/{name}"), row);
                AssertOutput(Assert.Single(list.EnumerateArray(), item => item.GetProperty("name").GetString() == name), row);
                AssertOutput(await ReadAsync(HttpMethod.Post, $"/v1/{name}:wait", new() { CanonicalName = name }), row);
            }

            async Task<JsonElement> ReadAsync(HttpMethod method, string path, WaitOperationRequest? body = null) {
                using var request = new HttpRequestMessage(method, path);
                request.Headers.Add(SchedulingAuthentication.CallerHeader, "authorized");
                if (body is not null) request.Content = JsonContent.Create(body, options: SchemataJson.Default);
                using var response = await client.SendAsync(request, ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            }
        });
    }

    private static void AssertOutput(JsonElement operation, SchemataJobExecution row) {
        Assert.Equal(row.CanonicalName, operation.GetProperty("name").GetString());
        var response = operation.GetProperty("response");
        if (row.Output is null) {
            Assert.False(response.TryGetProperty("output", out _));
            return;
        }

        var output = response.GetProperty("output");
        switch (row.Output) {
            case "plain text":
                Assert.Equal("plain text", output.GetString());
                break;
            case "null":
                Assert.Equal(JsonValueKind.Null, output.ValueKind);
                break;
            case "\"quoted\"":
                Assert.Equal("quoted", output.GetString());
                break;
            default:
                Assert.Equal(JsonValueKind.Object, output.ValueKind);
                Assert.Equal(1, output.GetProperty("k").GetInt32());
                break;
        }
    }

    private static string Address(ICanonicalName resource) => resource.CanonicalName ?? resource.Name ?? throw new InvalidOperationException("Missing resource address.");

}
