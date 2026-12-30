using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Resource.Grpc;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Tests.SchedulingTransport;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Transport.Grpc;
using Xunit;

namespace Schemata.Scheduling.Grpc.Integration.Tests;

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
            using var channel = GrpcChannel.ForAddress(client.BaseAddress!, new() { HttpClient = client });
            var model = host.Services.GetRequiredService<ResourceGrpcModel>().Model;
            var (job, otherJob, pending, terminal, visible) = await SchedulingManagementSeed.SeedPolicyAsync(host.ExecutionServices, ct);

            foreach (var (caller, status) in new[] {
                     ((string?)null, StatusCode.Unauthenticated),
                     ("no-permission", StatusCode.PermissionDenied),
                     ("filtered", StatusCode.NotFound),
                 }) {
                await Call<SchemataJob, GetRequest, SchemataJob>("GetJob", new() { CanonicalName = job.CanonicalName }, caller, status);
                await Call<SchemataJob, RunJobRequest, Operation>("RunJob", new() { CanonicalName = job.CanonicalName }, caller, status);
                await Call<SchemataJob, DeleteRequest, Empty>("DeleteJob", new() { CanonicalName = job.CanonicalName }, caller, status);
                await Call<SchemataJobExecution, GetRequest, Operation>("GetOperation", new() { CanonicalName = terminal.CanonicalName }, caller, status);
                await Call<SchemataJobExecution, WaitOperationRequest, Operation>("WaitOperation", new() { CanonicalName = terminal.CanonicalName }, caller, status);
                await Call<SchemataJobExecution, CancelOperationRequest, Operation>("CancelOperation", new() { CanonicalName = pending.CanonicalName }, caller, status);
                await Call<SchemataJobExecution, DeleteRequest, Operation>("DeleteOperation", new() { CanonicalName = terminal.CanonicalName }, caller, status);

                var listStatus = caller == "filtered" ? StatusCode.OK : status;
                var jobs = await Call<SchemataJob, ListRequest, ListResultBase<SchemataJob, SchemataJob>>("ListJobs", new(), caller, listStatus);
                var executions = await Call<SchemataJobExecution, ListRequest, ListResultBase<SchemataJobExecution, Operation>>("ListOperations", new(), caller, listStatus);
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
            await Call<SchemataJobExecution, Operation, Operation>("CreateOperation",
                new() { Name = "forbidden-create" }, authorized, StatusCode.Unimplemented);
            await Call<SchemataJobExecution, Operation, Operation>("UpdateOperation",
                new() { CanonicalName = terminal.CanonicalName }, authorized, StatusCode.Unimplemented);
            var readJob = await Call<SchemataJob, GetRequest, SchemataJob>("GetJob", new() { CanonicalName = job.CanonicalName }, authorized);
            Assert.Equal(job.CanonicalName, Address(readJob!));
            using (var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/{job.CanonicalName}")) {
                request.Headers.Add(SchedulingAuthentication.CallerHeader, authorized);
                using var response = await client.SendAsync(request, ct);
                Assert.Equal(mapBothTransports ? HttpStatusCode.OK : HttpStatusCode.NotFound, response.StatusCode);
                if (mapBothTransports) {
                    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    Assert.Equal(job.CanonicalName, body.RootElement.GetProperty("name").GetString());
                }
            }
            var listedJobs = await Call<SchemataJob, ListRequest, ListResultBase<SchemataJob, SchemataJob>>("ListJobs", new(), authorized);
            Assert.Equal(["jobs/hidden-job", "jobs/visible-job"], listedJobs!.Entities!.Select(Address).OrderBy(name => name, StringComparer.Ordinal));
            var listedExecutions = await Call<SchemataJobExecution, ListRequest, ListResultBase<SchemataJobExecution, Operation>>("ListOperations", new(), authorized);
            Assert.Equal(["operations/hidden-pending", "operations/hidden-terminal", "operations/visible-terminal"],
                listedExecutions!.Entities!.Select(Address).OrderBy(name => name, StringComparer.Ordinal));
            var read = await Call<SchemataJobExecution, GetRequest, Operation>("GetOperation", new() { CanonicalName = terminal.CanonicalName }, authorized);
            Assert.Equal(terminal.CanonicalName, Address(read!));
            var waited = await Call<SchemataJobExecution, WaitOperationRequest, Operation>("WaitOperation", new() { CanonicalName = terminal.CanonicalName }, authorized);
            Assert.Equal(terminal.CanonicalName, Address(waited!));
            Assert.True(waited!.Done);
            var cancelled = await Call<SchemataJobExecution, CancelOperationRequest, Operation>("CancelOperation", new() { CanonicalName = pending.CanonicalName }, authorized);
            Assert.Equal(pending.CanonicalName, Address(cancelled!));
            Assert.Equal(1, cancelled!.Error?.Code);
            await Call<SchemataJobExecution, DeleteRequest, Operation>("DeleteOperation", new() { CanonicalName = terminal.CanonicalName }, authorized);
            await Call<SchemataJob, DeleteRequest, Empty>("DeleteJob", new() { CanonicalName = otherJob.CanonicalName }, authorized);
            var run = await Call<SchemataJob, RunJobRequest, Operation>("RunJob",
                new() { CanonicalName = job.CanonicalName, Variables = new() { ["value"] = "override" } }, authorized);
            Assert.Equal(job.CanonicalName, run!.Metadata?.Job);
            var runName = Address(run);
            var completed = await Call<SchemataJobExecution, WaitOperationRequest, Operation>("WaitOperation", new() { CanonicalName = runName, Timeout = TimeSpan.FromSeconds(10) }, authorized);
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
                string rpc, TRequest input, string? caller, StatusCode expected = StatusCode.OK)
                where TEntity : class where TRequest : class where TResponse : class {
                var service = typeof(TEntity) == typeof(SchemataJob)
                    ? "Schemata.Scheduling.Skeleton.Entities.JobService"
                    : "Schemata.Scheduling.Skeleton.Entities.OperationService";
                var method = new Method<TRequest, TResponse>(MethodType.Unary, service, rpc,
                    GrpcMarshallers.Create<TRequest>(model), GrpcMarshallers.Create<TResponse>(model));
                var metadata = new Metadata();
                if (caller is not null) metadata.Add(SchedulingAuthentication.CallerHeader, caller);
                using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(headers: metadata, cancellationToken: ct), input);
                if (expected == StatusCode.OK) return await call.ResponseAsync;

                var error = await Assert.ThrowsAsync<RpcException>(() => call.ResponseAsync);
                Assert.Equal(expected, error.StatusCode);
                return null;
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
            using var channel = GrpcChannel.ForAddress(client.BaseAddress!, new() { HttpClient = client });
            var headers = new Metadata { { SchedulingAuthentication.CallerHeader, "authorized" } };
            var model = host.Services.GetRequiredService<ResourceGrpcModel>().Model;
            var list = await CallAsync<ListRequest, ListResultBase<SchemataJobExecution, Operation>>("ListOperations", new());
            var entries = list.Entities;
            Assert.NotNull(entries);
            Assert.Equal(rows.Length, entries.Count);
            foreach (var row in rows) {
                var name = row.CanonicalName!;
                AssertText(await CallAsync<GetRequest, Operation>("GetOperation", new() { CanonicalName = name }), row);
                AssertText(Assert.Single(entries, item => Address(item) == name), row);
                AssertText(await CallAsync<WaitOperationRequest, Operation>("WaitOperation", new() { CanonicalName = name }), row);
            }

            async Task<TResponse> CallAsync<TRequest, TResponse>(string rpc, TRequest request)
                where TRequest : class where TResponse : class {
                var method = new Method<TRequest, TResponse>(MethodType.Unary, GrpcResourceNaming.ServiceFullName(typeof(SchemataJobExecution)),
                    rpc, GrpcMarshallers.Create<TRequest>(model), GrpcMarshallers.Create<TResponse>(model));
                using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(headers: headers, cancellationToken: ct), request);
                return await call.ResponseAsync;
            }
        });
    }

    private static void AssertText(Operation operation, SchemataJobExecution row) {
        Assert.Equal(row.CanonicalName, Address(operation));
        Assert.Equal(row.Output, Assert.IsType<OperationResponse>(operation.Response).Output);
    }

    private static string Address(ICanonicalName resource) => resource.CanonicalName ?? resource.Name ?? throw new InvalidOperationException("Missing resource address.");

}
