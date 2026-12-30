using System;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Google.Rpc;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ProtoBuf.Grpc.Client;
using Schemata.Core.Building;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Resource.Grpc.Integration.Tests;

[Collection("GrpcIntegration")]
[Trait("Category", "Integration")]
public class ResourceGrpcIdempotencyShould
{
    private readonly WebAppFactory _factory;

    public ResourceGrpcIdempotencyShould(WebAppFactory factory) { _factory = factory; }

    [Fact]
    public async Task Create_DuplicateRequestId_CreatesOneOrder_AndReturnsTheFirstResponse() {
        var (channel, clientFactory) = _factory.CreateGrpcChannelWithClient();
        var client = channel.CreateGrpcService<IResourceService<IdempotentOrder, IdempotentOrderRequest, IdempotentOrder, IdempotentOrder>>(clientFactory);

        var requestId = Guid.NewGuid().ToString();
        var note      = $"seq-{requestId}";

        var first  = await client.CreateAsync(new() { Note = note, RequestId = requestId });
        var second = await client.CreateAsync(new() { Note = note, RequestId = requestId.ToUpperInvariant() });

        Assert.Equal(first!.CanonicalName, second!.CanonicalName);
        Assert.Equal(first!.Uid, second!.Uid);

        var listed = await client.ListAsync(new() { Filter = $"note=\"{note}\"" });
        Assert.Single(listed.Entities!);
    }

    [Fact]
    public async Task Create_ConcurrentDuplicates_ResolveToASingleMutation() {
        var (channel, clientFactory) = _factory.CreateGrpcChannelWithClient();
        var client = channel.CreateGrpcService<IResourceService<IdempotentOrder, IdempotentOrderRequest, IdempotentOrder, IdempotentOrder>>(clientFactory);

        var requestId = Guid.NewGuid().ToString();
        var note      = $"conc-{requestId}";

        var responses = await Task.WhenAll(Enumerable.Range(0, 4)
                                                     .Select(_ => client.CreateAsync(new() { Note = note, RequestId = requestId }).AsTask()));

        Assert.Single(responses.Select(r => r!.CanonicalName).Distinct());

        var listed = await client.ListAsync(new() { Filter = $"note=\"{note}\"" });
        Assert.Single(listed.Entities!);
    }

    [Fact]
    public async Task Create_SameRequestIdWithDifferentBody_FailsValidation() {
        var (channel, clientFactory) = _factory.CreateGrpcChannelWithClient();
        var client = channel.CreateGrpcService<IResourceService<IdempotentOrder, IdempotentOrderRequest, IdempotentOrder, IdempotentOrder>>(clientFactory);

        var requestId = Guid.NewGuid().ToString();

        var created = await client.CreateAsync(new() { Note = $"first-{requestId}", RequestId = requestId });
        Assert.NotNull(created!.CanonicalName);

        var error = await Assert.ThrowsAsync<RpcException>(() =>
            client.CreateAsync(new() { Note = $"changed-{requestId}", RequestId = requestId.ToUpperInvariant() }).AsTask());
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);

        var listed = await client.ListAsync(new() { Filter = $"note=\"changed-{requestId}\"" });
        Assert.True(listed.Entities is null || listed.Entities.Count == 0);
    }

    [Fact]
    public async Task Create_ReplayAfterRetentionExpiry_ExecutesFresh() {
        var clock = new ControllableTime(new DateTimeOffset(2026, 9, 2, 10, 0, 0, TimeSpan.Zero));
        using var factory = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            services.PostConfigure<SchemataResourceOptions>(options =>
                options.IdempotencyRetention = TimeSpan.FromSeconds(1));
        }));
        using var http = factory.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var clientFactory = ResourceTestClients.Create(factory.Services);
        var client = channel.CreateGrpcService<IResourceService<IdempotentOrder, IdempotentOrderRequest, IdempotentOrder, IdempotentOrder>>(clientFactory);

        var requestId = Guid.NewGuid().ToString();
        var note      = $"exp-{requestId}";

        var first = await client.CreateAsync(new() { Note = note, RequestId = requestId });

        clock.Advance(TimeSpan.FromSeconds(2));

        var replay = await client.CreateAsync(new() { Note = note, RequestId = requestId });
        Assert.NotEqual(first!.CanonicalName, replay!.CanonicalName);

        var listed = await client.ListAsync(new() { Filter = $"note=\"{note}\"" });
        Assert.Equal(2, listed.Entities!.Count);
    }

    [Theory]
    [InlineData(ResourceGrpcDispatchMode.Default)]
    [InlineData(ResourceGrpcDispatchMode.RabbitMqAfter)]
    public async Task Create_Duplicate_Payload_Conflict_And_Lost_Reply_Work_Across_Hosts_Without_Leaking_Internal_Fields(
        ResourceGrpcDispatchMode dispatchMode
    ) {
        var now   = new DateTimeOffset(2026, 9, 2, 11, 0, 0, TimeSpan.Zero);
        var clock = new ControllableTime(now);

        var factory = new ResourceGrpcDispatchFactory(
            dispatchMode,
            clientConfigure: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)),
            workerConfigure: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)),
            rabbitOptions: o => o.RequestTimeoutMs = 2_000,
            autoForward: dispatchMode == ResourceGrpcDispatchMode.Default);
        await factory.RunAsync(async ct => {

            var (channel, clientFactory) = factory.CreateGrpcChannelWithClient();
            using var channelScope = channel;
            var client  = channel.CreateGrpcService<IResourceService<IdempotentOrder, IdempotentOrderRequest, IdempotentOrder, IdempotentOrder>>(clientFactory);

            var requestId = Guid.NewGuid().ToString();
            var note      = $"grpc-remote-{requestId}";

            if (factory.IsRemote) {
                var broker = Assert.IsType<BrokerPair>(factory.Broker);
                // Lost reply after commit -> RPC fails, row persists on worker, replay reuses completed response.
                var firstCall = client.CreateAsync(new() { Note = note, RequestId = requestId }, new CallOptions(cancellationToken: ct)).AsTask();

                await broker.DeliverAsync(ct).WaitAsync(BrokerPair.Timeout, ct);
                _ = await broker.DropNextReplyAsync(ct).AsTask().WaitAsync(BrokerPair.Timeout, ct);
                var firstTag = Assert.Single(broker.Requests).DeliveryTag;
                Assert.Equal(firstTag, await broker.WaitForAckAsync(firstTag, BrokerPair.Timeout, ct));

                IdempotentOrder persisted;
                using (var checkScope = factory.ExecutionServices.CreateScope()) {
                    var rows = await checkScope.ServiceProvider.GetRequiredService<IRepository<IdempotentOrder>>()
                                               .ListAsync<IdempotentOrder>(q => q.Where(x => x.Note == note), ct)
                                               .ToListAsync(ct);
                    persisted = Assert.Single(rows);
                    Assert.StartsWith("idempotentOrders/", persisted.CanonicalName);
                }

                clock.Advance(TimeSpan.FromSeconds(3));
                var fault = await Assert.ThrowsAsync<RpcException>(() => firstCall.WaitAsync(BrokerPair.Timeout, ct));
                Assert.Equal(StatusCode.Internal, fault.StatusCode);
                Assert.Single(broker.Requests);

                broker.AutoForward = true;
                var replay = await client.CreateAsync(new() { Note = note, RequestId = requestId.ToUpperInvariant() },
                    new CallOptions(cancellationToken: ct)).AsTask().WaitAsync(BrokerPair.Timeout, ct);
                Assert.NotNull(replay);
                Assert.Equal(persisted.CanonicalName, replay.CanonicalName);
                Assert.Equal(persisted.Uid, replay.Uid);
                Assert.Equal(note, replay.Note);
                var replayTag = Assert.Single(broker.Requests, frame => frame.DeliveryTag != firstTag).DeliveryTag;
                Assert.Equal(replayTag, await broker.WaitForAckAsync(replayTag, BrokerPair.Timeout, ct));
            } else {
                var first  = await client.CreateAsync(new() { Note = note, RequestId = requestId }, new CallOptions(cancellationToken: ct));
                var second = await client.CreateAsync(new() { Note = note, RequestId = requestId.ToUpperInvariant() }, new CallOptions(cancellationToken: ct));
                Assert.Equal(first!.CanonicalName, second!.CanonicalName);
            }

            var conflict = await Assert.ThrowsAsync<RpcException>(() =>
                client.CreateAsync(new() { Note = note + "-changed", RequestId = requestId }, new CallOptions(cancellationToken: ct)).AsTask());
            Assert.Equal(StatusCode.InvalidArgument, conflict.StatusCode);
            var detail = Assert.Single(conflict.Trailers, t => t.Key == "grpc-status-details-bin");
            var status = Google.Rpc.Status.Parser.ParseFrom(detail.ValueBytes);
            Assert.Equal((int)StatusCode.InvalidArgument, status.Code);
            var requestIdViolation = Assert.Single(status.Details.Single(value => value.Is(BadRequest.Descriptor))
                .Unpack<BadRequest>().FieldViolations);
            Assert.Equal("request_id", requestIdViolation.Field);
            Assert.Equal("REQUEST_ID_PAYLOAD_MISMATCH", requestIdViolation.Reason);

            var listed = await client.ListAsync(new() { Filter = $"note=\"{note}\"" }, new CallOptions(cancellationToken: ct));
            Assert.Equal(note, Assert.Single(listed.Entities!).Note);
            var changed = await client.ListAsync(new() { Filter = $"note=\"{note}-changed\"" }, new CallOptions(cancellationToken: ct));
            Assert.True(changed.Entities is null or { Count: 0 });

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
            AssertNoForbiddenProperty(doc.RootElement.GetProperty("Body"));
        }
    }

    private static void AssertNoForbiddenProperty(JsonElement element) {
        if (element.ValueKind == JsonValueKind.Object) {
            foreach (var prop in element.EnumerateObject()) {
                Assert.False(string.Equals(prop.Name, "Principal", StringComparison.OrdinalIgnoreCase));
                Assert.False(string.Equals(prop.Name, "Dispatch", StringComparison.OrdinalIgnoreCase));
                AssertNoForbiddenProperty(prop.Value);
            }
        } else if (element.ValueKind == JsonValueKind.Array) {
            foreach (var item in element.EnumerateArray()) {
                AssertNoForbiddenProperty(item);
            }
        }
    }
}
