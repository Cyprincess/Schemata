using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using RabbitMQ.Client;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch.RabbitMq.Runtime;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests;

public class RequestWireNameShould
{
    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Publish_Using_The_Registered_Name_As_The_Routing_Key() {
        using var broker = new RequestConsumerChannel();
        IAsyncBasicConsumer? replyConsumer = null;
        broker.Channel.Setup(channel => channel.BasicConsumeAsync(
            "amq.rabbitmq.reply-to", true, It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
              .Callback<string, bool, string, bool, bool, IDictionary<string, object?>?, IAsyncBasicConsumer, CancellationToken>(
                  (_, _, _, _, _, _, consumer, _) => replyConsumer = consumer)
              .ReturnsAsync("direct-tag");
        broker.Channel.Setup(channel => channel.BasicPublishAsync(
            "schemata.requests", "pricing.quote", true, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
              .Returns(async (string _, string rk, bool _, BasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken ct) => {
                  var opened = broker.Protection.OpenRequest(body.ToArray(), rk, properties.CorrelationId!);
                  var reply  = new ReplyEnvelope(opened.Contract, opened.CorrelationId, opened.Deadline,
                      new ReplyValue(JsonSerializer.SerializeToElement(9.99m)), null);
                  await replyConsumer!.HandleBasicDeliverAsync(
                      "direct-tag", 1, false, string.Empty, "amq.rabbitmq.reply-to",
                      new BasicProperties { CorrelationId = opened.CorrelationId, ContentType = "application/octet-stream" },
                      broker.Protection.ProtectReply(reply), ct);
              });

        var services = new ServiceCollection();
        services.AddSingleton(broker.ProtectionProvider);
        services.AddSingleton(broker.Connections);
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(o => o.ServiceName = RequestConsumerChannel.DefaultServiceName);
        services.AddRequestContract<PriceQuery, decimal>("pricing.quote");

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var dispatcher           = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        Assert.Equal(9.99m, await dispatcher.SendAsync<PriceQuery, decimal>(new("sku-0")));
        broker.Channel.Verify(channel => channel.BasicPublishAsync(
            "schemata.requests", "pricing.quote", true, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("pricing.quote", true)]
    [InlineData("Pricing.quote", false)]
    [Trait("Layer", "Integration")]
    public async Task Bind_And_Decode_Only_The_Registered_Routing_Key(string routingKey, bool known) {
        using var broker = new RequestConsumerChannel();
        byte[]? replyBytes = null;
        broker.Channel.Setup(channel => channel.BasicPublishAsync(
            string.Empty, RequestConsumerChannel.DefaultReplyTo, false, It.IsAny<BasicProperties>(),
            It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
              .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                  (_, _, _, _, body, _) => replyBytes = body.ToArray())
              .Returns(ValueTask.CompletedTask);

        await using var provider = broker.AddConsumer(new ServiceCollection())
              .AddScoped<IRequestHandler<PriceQuery, decimal>, PriceHandler>()
              .AddRequestContract<PriceQuery, decimal>("pricing.quote")
              .AddRequestContract<PriceQuery, decimal>("pricing.quote")
              .BuildServiceProvider();
        var host = provider.GetRequiredService<IHostedService>();

        await broker.DeliverAsync(host, routingKey);

        broker.Channel.Verify(channel => channel.QueueBindAsync("requests", "schemata.requests", "pricing.quote",
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);

        if (known) {
            Assert.NotNull(replyBytes);
            var opened = broker.Protection.OpenReply(replyBytes, "pricing.quote", "corr-42");
            Assert.Equal(8.25m, opened.Body!.Value.GetDecimal());
        } else {
            Assert.Null(replyBytes);
        }

        broker.Channel.Verify(channel => channel.BasicAckAsync(42, false, It.IsAny<CancellationToken>()),
            known ? Times.Once() : Times.Never());
        broker.Channel.Verify(channel => channel.BasicNackAsync(42, false, false, It.IsAny<CancellationToken>()),
            known ? Times.Never() : Times.Once());
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public void Round_Trip_Closed_Contracts_Across_Containers_Regardless_Of_Registration_Order() {
        var originServices = new ServiceCollection();
        originServices.AddRabbitMqRequestDispatcher(o => o.ServiceName = "catalog");
        originServices.AddRequestContract<PriceQuery, decimal>("pricing.quote");
        originServices.AddRequestContract<StockQuery, int>("inventory.stock");

        var workerServices = new ServiceCollection();
        workerServices.AddRabbitMqRequestDispatcher(o => o.ServiceName = "catalog");
        workerServices.AddRequestContract<StockQuery, int>("inventory.stock");
        workerServices.AddRequestContract<PriceQuery, decimal>("pricing.quote");

        using var originRoot  = originServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var workerRoot  = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var originScope = originRoot.CreateScope();
        using var workerScope = workerRoot.CreateScope();

        var origin   = originScope.ServiceProvider;
        var worker   = workerScope.ServiceProvider;
        var sender   = originRoot.GetRequiredService<RequestContracts>();
        var receiver = workerRoot.GetRequiredService<RequestContracts>();

        var contract = sender.Require(typeof(PriceQuery), typeof(decimal));
        var remote   = receiver.Require(contract.Name);
        var body     = contract.EncodeRequest(new PriceQuery("sku-7"), origin);
        var query    = Assert.IsType<PriceQuery>(remote.DecodeRequest(body, null, worker));
        Assert.Equal("sku-7", query.Product);
        var price = remote.EncodeResponse(19.95m, worker);
        Assert.Equal(19.95m, Assert.IsType<decimal>(contract.DecodeResponse(price, origin)));
        Assert.Throws<InvalidOperationException>(() => sender.Require(typeof(PriceQuery), typeof(int)));
        Assert.Throws<InvalidOperationException>(() => sender.Require(typeof(UnregisteredQuery), typeof(string)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Layer", "Integration")]
    public void Prefer_Closed_Domain_Codec_Over_Default_Codec_In_Both_Registration_Orders(bool registerCustomFirst) {
        var services = new ServiceCollection();
        if (registerCustomFirst) {
            services.AddScoped<IRequestCodec<PriceQuery, decimal>, CustomPriceCodec>();
            services.AddRabbitMqRequestDispatcher(o => o.ServiceName = "catalog");
        } else {
            services.AddRabbitMqRequestDispatcher(o => o.ServiceName = "catalog");
            services.AddScoped<IRequestCodec<PriceQuery, decimal>, CustomPriceCodec>();
        }

        services.AddRequestContract<PriceQuery, decimal>("pricing.quote");

        using var root  = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = root.CreateScope();

        var contract = root.GetRequiredService<RequestContracts>().Require(typeof(PriceQuery), typeof(decimal));
        var encoded  = contract.EncodeRequest(new PriceQuery("sku-9"), scope.ServiceProvider);
        Assert.Equal("sku-9", encoded.GetProperty("custom_code").GetString());

        var decoded = Assert.IsType<PriceQuery>(contract.DecodeRequest(encoded, null, scope.ServiceProvider));
        Assert.Equal("sku-9", decoded.Product);

        var encodedResp = contract.EncodeResponse(12.34m, scope.ServiceProvider);
        Assert.Equal(1234L, encodedResp.GetProperty("cents").GetInt64());
        Assert.Equal(12.34m, Assert.IsType<decimal>(contract.DecodeResponse(encodedResp, scope.ServiceProvider)));
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public void Strip_Request_Principal_Preserve_Dictionary_Keys_And_Enforce_Null_And_Unit_Semantics() {
        var services = new ServiceCollection();
        services.AddRabbitMqRequestDispatcher(o => o.ServiceName = "catalog");
        services.AddRequestContract<PrincipalPayloadRequest, string?>("test.nullable");
        services.AddRequestContract<UnitActionRequest, Unit>("test.unit");
        services.AddRequestContract<PriceQuery, decimal>("pricing.quote");

        using var root  = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = root.CreateScope();
        var sp          = scope.ServiceProvider;
        var contracts   = root.GetRequiredService<RequestContracts>();

        // 1. IRequestPrincipal.Principal is stripped on encode, ignored if forged in JSON, and set only from verified caller.
        var caller   = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "bob")], "Bearer"));
        var metadata = new Dictionary<string, string> { ["ExactKey"] = "v1", ["nested.Key"] = "v2" };
        var nullable = contracts.Require("test.nullable");

        var encoded = nullable.EncodeRequest(new PrincipalPayloadRequest(metadata) { Principal = caller }, sp);
        Assert.False(encoded.TryGetProperty("principal", out _));
        Assert.Equal("v1", encoded.GetProperty("metadata").GetProperty("ExactKey").GetString());
        Assert.Equal("v2", encoded.GetProperty("metadata").GetProperty("nested.Key").GetString());

        using var forgedDoc = JsonDocument.Parse(
            """{"metadata":{"ExactKey":"v1"},"principal":{"identity":{"name":"forged"}}}""");
        var decodedNull = Assert.IsType<PrincipalPayloadRequest>(
            nullable.DecodeRequest(forgedDoc.RootElement, null, sp));
        Assert.Null(decodedNull.Principal);

        var decodedCaller = Assert.IsType<PrincipalPayloadRequest>(
            nullable.DecodeRequest(forgedDoc.RootElement, caller, sp));
        Assert.Same(caller, decodedCaller.Principal);

        // 2. Nullable reference response preserves JSON null.
        var nullResp = nullable.EncodeResponse(null, sp);
        Assert.Equal(JsonValueKind.Null, nullResp.ValueKind);
        Assert.Null(nullable.DecodeResponse(nullResp, sp));

        // 3. Non-nullable value type rejects JSON null as format error.
        var priceContract = contracts.Require("pricing.quote");
        using var nullDoc = JsonDocument.Parse("null");
        Assert.Throws<InvalidDataException>(() => priceContract.DecodeResponse(nullDoc.RootElement, sp));

        // 4. Unit encodes as {} and restores as Unit.Value.
        var unitContract = contracts.Require("test.unit");
        var unitJson     = unitContract.EncodeResponse(Unit.Value, sp);
        Assert.Equal(JsonValueKind.Object, unitJson.ValueKind);
        Assert.Empty(unitJson.EnumerateObject());
        Assert.Same(Unit.Value, unitContract.DecodeResponse(unitJson, sp));

        foreach (var invalidUnit in new[] { """{"value":null}""", "[]", "null" }) {
            using var document = JsonDocument.Parse(invalidUnit);
            Assert.Throws<InvalidDataException>(() => unitContract.DecodeResponse(document.RootElement, sp));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Layer", "Integration")]
    public void Reject_Each_Forbidden_Nested_Member_Independently(bool reflection) {
        var services = new ServiceCollection();
        services.AddRabbitMqRequestDispatcher(o => o.ServiceName = "catalog");
        services.AddRequestContract<NestedReflectionRequest, string>("test.reflection");
        services.AddRequestContract<NestedPrincipalRequest, string>("test.principal");

        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var contracts = root.GetRequiredService<RequestContracts>();
        var contract = contracts.Require(reflection ? "test.reflection" : "test.principal");
        IMessage payload = reflection
            ? new NestedReflectionRequest(new(typeof(string)))
            : new NestedPrincipalRequest(new(new ClaimsPrincipal(new ClaimsIdentity("Bearer"))));

        var error = Assert.Throws<NotSupportedException>(() => contract.EncodeRequest(payload, scope.ServiceProvider));
        Assert.Contains("is not permitted in default request dispatch payloads.", error.Message, StringComparison.Ordinal);
    }

    private sealed record PriceQuery(string Product = "") : IRequest<decimal>;

    private sealed record StockQuery(string Sku) : IRequest<int>;

    private sealed record UnregisteredQuery(string Id) : IRequest<string>;

    private sealed record PrincipalPayloadRequest(Dictionary<string, string> Metadata) : IRequest<string?>, IRequestPrincipal
    {
        public ClaimsPrincipal? Principal { get; set; }
    }

    private sealed record UnitActionRequest(string Id) : IRequest<Unit>;

    private sealed record NestedReflectionRequest(ReflectionPayload Payload) : IRequest<string>;
    private sealed record ReflectionPayload(Type RuntimeType);

    private sealed record NestedPrincipalRequest(PrincipalPayload Payload) : IRequest<string>;
    private sealed record PrincipalPayload(ClaimsPrincipal Identity);

    private sealed class CustomPriceCodec : IRequestCodec<PriceQuery, decimal>
    {
        public JsonElement EncodeRequest(PriceQuery request) =>
            JsonSerializer.SerializeToElement(new { custom_code = request.Product });

        public PriceQuery DecodeRequest(JsonElement body, ClaimsPrincipal? principal) =>
            new(body.GetProperty("custom_code").GetString()!);

        public JsonElement EncodeResponse(decimal response) =>
            JsonSerializer.SerializeToElement(new { cents = (long)(response * 100m) });

        public decimal DecodeResponse(JsonElement body) =>
            body.GetProperty("cents").GetInt64() / 100m;
    }

    private sealed class PriceHandler : IRequestHandler<PriceQuery, decimal>
    {
        public Task<decimal> HandleAsync(PriceQuery request, AdviceContext context, CancellationToken ct = default) =>
            Task.FromResult(8.25m);
    }
}
