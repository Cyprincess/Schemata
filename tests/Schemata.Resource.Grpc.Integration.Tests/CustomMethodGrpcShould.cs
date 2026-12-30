using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Resource.Foundation;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;
using Xunit;

namespace Schemata.Resource.Grpc.Integration.Tests;

[Trait("Category", "Integration")]
[Collection("GrpcIntegration")]
public class CustomMethodGrpcShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public CustomMethodGrpcShould(WebAppFactory factory) { _factory = factory; }

    [Fact]
    public async Task Announce_Without_Name_Returns_InvalidArgument_Before_Handler() {
        var error = await Assert.ThrowsAsync<RpcException>(() =>
            Call<LockedStudent, LockedAnnounceRequest, LockedStudent>("announce", new()));

        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Fact]
    public async Task Undelete_And_Expunge_Invoke_BuiltIn_Grpc_Methods() {
        var deleted = TrashRow(deleted: true);
        var live    = TrashRow(deleted: false);
        await SeedTrashAsync(deleted);
        await SeedAsync(live);

        var restored = await Call<Trash, UndeleteResourceRequest<Trash, Trash>, Trash>(
            "undelete", new() { CanonicalName = deleted.CanonicalName });
        var error = await Assert.ThrowsAsync<RpcException>(() =>
            Call<Trash, ExpungeResourceRequest<Trash>, EmptyResourceResponse>(
                "expunge", new() { CanonicalName = live.CanonicalName }));
        Assert.Null(restored.DeleteTime);
        Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
    }

    [Fact]
    public async Task Undelete_Live_Returns_AlreadyExists_And_Missing_Returns_NotFound() {
        var live = TrashRow(deleted: false);
        await SeedAsync(live);

        var exists = await Assert.ThrowsAsync<RpcException>(() =>
            Call<Trash, UndeleteResourceRequest<Trash, Trash>, Trash>(
                "undelete", new() { CanonicalName = live.CanonicalName }));
        var missing = await Assert.ThrowsAsync<RpcException>(() =>
            Call<Trash, UndeleteResourceRequest<Trash, Trash>, Trash>(
                "undelete", new() { CanonicalName = "trashes/missing" }));
        Assert.Equal(StatusCode.AlreadyExists, exists.StatusCode);
        Assert.Equal(StatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Undelete_NoWrite_Returns_Empty_Grpc_Response_Without_Faulting() {
        var row = TrashRow(deleted: true);
        row.FullName = "NoWrite";
        using (var scope = _factory.Services.CreateScope()) {
            var dbFactory = scope.ServiceProvider.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<TestDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync();
            db.Trashes.Add(row);
            await db.SaveChangesAsync();
        }

        var response = await Call<Trash, UndeleteResourceRequest<Trash, Trash>, Trash>(
            "undelete", new() { CanonicalName = row.CanonicalName });

        Assert.NotNull(response);
        Assert.Null(response.CanonicalName);
        Assert.Null(response.FullName);
        Assert.Null(response.DeleteTime);
    }

    [Fact]
    public async Task Purge_Preview_Returns_Operation_And_Stages_Request() {
        var operation = await Call<Trash, PurgeResourceRequest<Trash>, Operation>(
            "purge", new() { Filter = "*", Language = "aip", Force = false });
        using var scope = _factory.Services.CreateScope();
        var executions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        var execution = await executions.FirstOrDefaultAsync(query => query.Where(row => row.Method == "purge"));
        Assert.NotNull(execution);
        Assert.Equal(execution.CanonicalName, operation.Name ?? operation.CanonicalName);
        Assert.NotNull(execution.ArgsJson);
        var args = System.Text.Json.JsonSerializer.Deserialize<PurgeOperationArgs>(execution.ArgsJson, SchemataJson.Default);
        Assert.NotNull(args);
        Assert.False(args.Force);
    }

    [Theory]
    [InlineData(ResourceGrpcDispatchMode.Default)]
    [InlineData(ResourceGrpcDispatchMode.RabbitMqAfter)]
    public async Task Custom_Methods_Preserve_Addressing_Status_Structured_Errors_And_Keep_Principal_And_Dispatch_Off_Wire(
        ResourceGrpcDispatchMode dispatchMode
    ) {
        var factory = new ResourceGrpcDispatchFactory(dispatchMode);
        await factory.RunAsync(async ct => {
            using var channel = factory.CreateGrpcChannel();

            var invalid = await Assert.ThrowsAsync<RpcException>(() =>
                CallOn<LockedStudent, LockedAnnounceRequest, LockedStudent>(channel, "announce", new()));
            Assert.Equal(StatusCode.InvalidArgument, invalid.StatusCode);
            Assert.Contains(invalid.Trailers, t => t.Key == "grpc-status-details-bin");

            var deleted = TrashRow(deleted: true);
            await SeedTrashOnAsync(factory.ExecutionServices, deleted);
            var restored = await CallOn<Trash, UndeleteResourceRequest<Trash, Trash>, Trash>(
                channel, "undelete", new() { CanonicalName = deleted.CanonicalName });
            Assert.Null(restored.DeleteTime);

            var purgeOp = await CallOn<Trash, PurgeResourceRequest<Trash>, Operation>(
                channel, "purge", new() { Filter = "*", Language = "aip", Force = false });
            Assert.False(string.IsNullOrWhiteSpace(purgeOp.Name ?? purgeOp.CanonicalName));

            if (factory.IsRemote) {
                AssertWireExcludesPrincipalAndDispatch(factory.Broker!, factory.Services);
            }
        });
    }

    private static void AssertWireExcludesPrincipalAndDispatch(BrokerPair broker, IServiceProvider clientServices) {
        var serviceName = clientServices.GetRequiredService<IOptions<RabbitMqRequestOptions>>().Value.ServiceName;
        var protector = broker.ProtectionProvider
                              .CreateProtector("Schemata.Dispatch.RabbitMq.v1")
                              .CreateProtector(serviceName)
                              .CreateProtector("request");

        Assert.NotEmpty(broker.Requests);
        foreach (var frame in broker.Requests) {
            var plaintext = Encoding.UTF8.GetString(protector.Unprotect(frame.Body));
            using var doc = JsonDocument.Parse(plaintext);
            var body = doc.RootElement.GetProperty("Body");
            AssertNoForbiddenProperty(body);
        }
    }

    private static void AssertNoForbiddenProperty(JsonElement element) {
        if (element.ValueKind == JsonValueKind.Object) {
            foreach (var prop in element.EnumerateObject()) {
                Assert.False(string.Equals(prop.Name, "Principal", StringComparison.OrdinalIgnoreCase),
                    $"External wire request body leaked '{prop.Name}'.");
                Assert.False(string.Equals(prop.Name, "Dispatch", StringComparison.OrdinalIgnoreCase),
                    $"External wire request body leaked '{prop.Name}'.");
                AssertNoForbiddenProperty(prop.Value);
            }
        } else if (element.ValueKind == JsonValueKind.Array) {
            foreach (var item in element.EnumerateArray()) {
                AssertNoForbiddenProperty(item);
            }
        }
    }

    private static async Task<TResponse> CallOn<TEntity, TRequest, TResponse>(GrpcChannel channel, string verb, TRequest request)
        where TEntity : class
        where TRequest : class
        where TResponse : class {
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(TRequest));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(TResponse));
        var descriptor = ResourceNameDescriptor.ForType<TEntity>();
        var method = new Method<TRequest, TResponse>(
            MethodType.Unary,
            GrpcResourceNaming.ServiceFullName(typeof(TEntity)),
            GrpcResourceNaming.CustomMethodName(descriptor, verb),
            GrpcMarshallers.Create<TRequest>(model),
            GrpcMarshallers.Create<TResponse>(model));
        using var budget = new CancellationTokenSource(BrokerPair.Timeout);
        var ct = budget.Token;
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(cancellationToken: ct), request);
        return await call.ResponseAsync.WaitAsync(BrokerPair.Timeout, ct);
    }

    private static async Task SeedOnAsync<TEntity>(IServiceProvider services, TEntity entity) where TEntity : class {
        using var scope = services.CreateScope();
        var repository  = scope.ServiceProvider.GetRequiredService<IRepository<TEntity>>();
        await repository.AddAsync(entity);
        await repository.CommitAsync();
    }

    private static async Task SeedTrashOnAsync(IServiceProvider services, Trash row) {
        await SeedOnAsync(services, row);
        using var scope = services.CreateScope();
        var repository  = scope.ServiceProvider.GetRequiredService<IRepository<Trash>>();
        row.DeleteTime = DateTime.UtcNow;
        await repository.UpdateAsync(row);
        await repository.CommitAsync();
    }

    private async Task<TResponse> Call<TEntity, TRequest, TResponse>(string verb, TRequest request, WebApplicationFactory<Program>? host = null)
        where TEntity : class
        where TRequest : class
        where TResponse : class {
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(TRequest));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(TResponse));
        var descriptor = ResourceNameDescriptor.ForType<TEntity>();
        var method = new Method<TRequest, TResponse>(
            MethodType.Unary,
            GrpcResourceNaming.ServiceFullName(typeof(TEntity)),
            GrpcResourceNaming.CustomMethodName(descriptor, verb),
            GrpcMarshallers.Create<TRequest>(model),
            GrpcMarshallers.Create<TResponse>(model));
        using var client = (host ?? _factory).CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(client.BaseAddress!, new() { HttpClient = client });
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(), request);
        return await call.ResponseAsync;
    }

    private async Task SeedAsync<TEntity>(TEntity entity, IServiceProvider? services = null) where TEntity : class {
        using var scope = (services ?? _factory.Services).CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEntity>>();
        await repository.AddAsync(entity);
        await repository.CommitAsync();
    }

    private async Task SeedTrashAsync(Trash row) {
        await SeedAsync(row);
        using var scope = _factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Trash>>();
        row.DeleteTime = DateTime.UtcNow;
        await repository.UpdateAsync(row);
        await repository.CommitAsync();
    }

    private static Trash TrashRow(bool deleted) {
        var uid  = Guid.NewGuid();
        var name = $"trash-{uid:n}";
        return new() {
            Uid = uid, Name = name, CanonicalName = $"trashes/{name}", Timestamp = Guid.NewGuid(),
            DeleteTime = deleted ? DateTime.UtcNow : null,
        };
    }
}
