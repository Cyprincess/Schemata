using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Resource.Grpc;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Tests.SchedulingTransport;
using Schemata.Transport.Grpc;
using Xunit;

namespace Schemata.Scheduling.Grpc.Integration.Tests;

public sealed class SchedulingCustomRpcShould
{
    private const string Jobs = "Schemata.Scheduling.Skeleton.Entities.JobService";
    private const string Operations = "Schemata.Scheduling.Skeleton.Entities.OperationService";

    [Fact]
    public async Task RunJob_Projects_The_Selected_Scheduler_Operation() {
        await using var factory = new SchedulingDispatchFactory(useSecurity: false);
        using var selected = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => {
            services.RemoveAll<IScheduler<SchemataJob, SchemataJobExecution>>();
            services.AddSingleton<IScheduler<SchemataJob, SchemataJobExecution>>(
                new SelectedScheduler("jobs/selected", "grpc-selected", "reports/grpc-selected"));
        }));
        using var ct = new CancellationTokenSource(BrokerPair.Timeout);
        await SeedAsync(selected.Services, new SchemataJob {
            Uid = Guid.NewGuid(), Name = "selected", CanonicalName = "jobs/selected", State = JobState.Active,
            JobKey = SecurityProbeJob.Key, Subject = "reports/daily",
        }, ct.Token);
        using var http = selected.CreateClient();
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var operation = await Call<RunJobRequest>(channel, selected.Services, Jobs, "RunJob", new() { CanonicalName = "jobs/selected" }, ct.Token);

        Assert.Equal("operations/grpc-selected", operation.CanonicalName ?? operation.Name);
        Assert.Equal("reports/grpc-selected", operation.Metadata?.Subject);
    }

    [Theory]
    [InlineData(SchedulingDispatchMode.Default)]
    [InlineData(SchedulingDispatchMode.RabbitMqAfter)]
    public async Task Custom_Rpcs_Preserve_Addresses_Terminal_States_And_Structured_Status(SchedulingDispatchMode mode) {
        var factory = new SchedulingDispatchFactory(mode, useSecurity: false);
        await factory.RunAsync(async ct => {
            using var http = factory.CreateClient();
            using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
            var worker = factory.ExecutionServices;
            var mounted = factory.Services;
            await SeedAsync(worker, new SchemataJob {
                Uid = Guid.NewGuid(), Name = "runnable", CanonicalName = "jobs/runnable", JobKey = SecurityProbeJob.Key, State = JobState.Active,
                Variables = new() { ["value"] = "original" },
            }, ct);
            await SeedAsync(worker, new SchemataJob {
                Uid = Guid.NewGuid(), Name = "unrunnable", CanonicalName = "jobs/unrunnable", JobKey = "missing-job-type", State = JobState.Active,
            }, ct);
            var run = await Call<RunJobRequest>(channel, mounted, Jobs, "RunJob", new() { CanonicalName = "jobs/runnable" }, ct);
            Assert.StartsWith("operations/", run.CanonicalName ?? run.Name);
            if (factory.Broker is { } broker) {
                var tag = Assert.Single(broker.Requests).DeliveryTag;
                Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
            }
            var missing = await Assert.ThrowsAsync<RpcException>(() => Call<RunJobRequest>(channel, mounted, Jobs, "RunJob",
                new() { CanonicalName = "jobs/missing" }, ct));
            Assert.Equal(StatusCode.NotFound, missing.StatusCode);
            Assert.Contains(missing.Trailers, entry => entry.Key == "grpc-status-details-bin");
            var unrunnable = await Assert.ThrowsAsync<RpcException>(() => Call<RunJobRequest>(channel, mounted, Jobs, "RunJob",
                new() { CanonicalName = "jobs/unrunnable" }, ct));
            Assert.Equal(StatusCode.FailedPrecondition, unrunnable.StatusCode);

            var pending = new SchemataJobExecution { Uid = Guid.NewGuid(), Name = "pending", CanonicalName = "operations/pending", State = ExecutionState.Pending, Method = "test", StartTime = DateTime.UtcNow.AddHours(1) };
            var done = new SchemataJobExecution { Uid = Guid.NewGuid(), Name = "done", CanonicalName = "operations/done", State = ExecutionState.Succeeded,
                Method = "test", StartTime = DateTime.UtcNow.AddHours(-1), EndTime = DateTime.UtcNow };
            await SeedAsync(worker, pending, ct);
            await SeedAsync(worker, done, ct);
            var cancelled = await Call<CancelOperationRequest>(channel, mounted, Operations, "CancelOperation", new() { CanonicalName = pending.CanonicalName }, ct);
            Assert.True(cancelled.Done);
            Assert.Equal(1, cancelled.Error?.Code);
            var waited = await Call<WaitOperationRequest>(channel, mounted, Operations, "WaitOperation",
                new() { CanonicalName = done.CanonicalName, Timeout = TimeSpan.FromMilliseconds(50) }, ct);
            Assert.True(waited.Done);
            Assert.Null(waited.Error);
            Assert.Equal(done.CanonicalName, waited.CanonicalName ?? waited.Name);

            var absentCancel = await Assert.ThrowsAsync<RpcException>(() => Call<CancelOperationRequest>(channel, mounted, Operations, "CancelOperation",
                new() { CanonicalName = "operations/missing" }, ct));
            var absentWait = await Assert.ThrowsAsync<RpcException>(() => Call<WaitOperationRequest>(channel, mounted, Operations, "WaitOperation",
                new() { CanonicalName = "operations/missing", Timeout = TimeSpan.FromMilliseconds(10) }, ct));
            Assert.Equal(StatusCode.NotFound, absentCancel.StatusCode);
            Assert.Equal(StatusCode.NotFound, absentWait.StatusCode);

            if (factory.Broker is { } remote) {
                var serviceName = mounted.GetRequiredService<IOptions<RabbitMqRequestOptions>>().Value.ServiceName;
                var protector = remote.ProtectionProvider.CreateProtector("Schemata.Dispatch.RabbitMq.v1").CreateProtector(serviceName).CreateProtector("request");
                foreach (var frame in remote.Requests) {
                    using var envelope = JsonDocument.Parse(protector.Unprotect(frame.Body));
                    AssertKeepsInternalFieldsOffWire(envelope.RootElement.GetProperty("Body"));
                }
            }
        });
    }

    private static void AssertKeepsInternalFieldsOffWire(JsonElement element) {
        if (element.ValueKind == JsonValueKind.Object) {
            foreach (var property in element.EnumerateObject()) {
                Assert.False(string.Equals(property.Name, "principal", StringComparison.OrdinalIgnoreCase));
                Assert.False(string.Equals(property.Name, "dispatch", StringComparison.OrdinalIgnoreCase));
                AssertKeepsInternalFieldsOffWire(property.Value);
            }
        } else if (element.ValueKind == JsonValueKind.Array) {
            foreach (var item in element.EnumerateArray()) AssertKeepsInternalFieldsOffWire(item);
        }
    }

    private static async Task<Operation> Call<TRequest>(GrpcChannel channel, IServiceProvider services, string service, string name, TRequest input, CancellationToken ct)
        where TRequest : class {
        var model = services.GetRequiredService<ResourceGrpcModel>().Model;
        var method = new Method<TRequest, Operation>(MethodType.Unary, service, name,
            GrpcMarshallers.Create<TRequest>(model), GrpcMarshallers.Create<Operation>(model));
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(cancellationToken: ct), input);
        return await call.ResponseAsync;
    }

    private static async Task SeedAsync<TEntity>(IServiceProvider services, TEntity row, CancellationToken ct) where TEntity : class {
        await using var scope = services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEntity>>();
        await repository.AddAsync(row, ct);
        await repository.CommitAsync(ct);
    }
}
