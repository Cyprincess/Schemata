using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Push.Grpc.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Tests.Fixtures;
using Schemata.Transport.Grpc;
using Xunit;

namespace Schemata.Push.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushWireShould
{
    private sealed class Factory(Action<IServiceCollection>? configure = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) {
            builder.UseEnvironment("Testing").UseContentRoot(AppContext.BaseDirectory);
            builder.ConfigureServices(services => {
                var secondary = services.Single(descriptor => descriptor.ServiceType == typeof(IPushControlPolicy)
                                                            && Equals(descriptor.ServiceKey, "later"));
                services.Remove(secondary);
                configure?.Invoke(services);
            });
        }
    }

    private static HttpClient Http(WebApplicationFactory<Program> factory, string owner = "users/operator", string permissions = "push.send") {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Owner", owner);
        http.DefaultRequestHeaders.Add("X-Permissions", permissions);
        return http;
    }

    private static PushRpc Grpc(WebApplicationFactory<Program> factory, HttpClient http) {
        var model = factory.Services.GetRequiredService<PushGrpcModel>();
        return new(GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http }), model);
    }

    private static StringContent Json(string text) => new(text, Encoding.UTF8, "application/json");
    private static RecordingTransport Receiver(WebApplicationFactory<Program> factory) => Receiver(factory.Services);
    private static RecordingTransport Receiver(IServiceProvider services) => (RecordingTransport)services.GetRequiredKeyedService<IPushTransport>("ok");

    [Theory]
    [InlineData(PushGrpcDispatchMode.Default, new byte[] { 0, 255, 1, 128 })]
    [InlineData(PushGrpcDispatchMode.Default, new byte[] { })]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter, new byte[] { 0, 255, 1, 128 })]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter, new byte[] { })]
    public async Task Preserve_Content_Bytes_Nonzero_Mode_And_Independent_Subject_Through_Both_Bindings(
        PushGrpcDispatchMode dispatchMode,
        byte[]               payload
    ) {
        var factory = new PushGrpcDispatchFactory(dispatchMode);
        await factory.RunAsync(async unusedToken => {
            using var http    = Http(factory);
            var b64           = Convert.ToBase64String(payload);

            var response = await http.PostAsync("/v1/push/subscriptions:send", Json($$"""
                {"id":"wire-1","mode":"immediate","content":{"contract":"test.bytes.v1","media_type":"application/octet-stream","bytes":"{{b64}}"},
                 "target":{"kind":"recipient","subject":"users/wire-subscriber","topic":"payment.authorized"},
                 "subject":"payments/payment-17","source":"/billing",
                 "occurred_at":"2026-08-31T23:57:00Z"}
                """));
            response.EnsureSuccessStatusCode();

            using var grpc = Grpc(factory, http);
            var result = await grpc.SendAsync(new() {
                Id        = "wire-2",
                Mode      = PushWireMode.Immediate,
                Content   = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = payload },
                Target    = new() { Kind = PushTargetKind.Recipient, Subject = WireBindings.Owner, Topic = "payment.authorized" },
                Subject   = "payments/payment-17",
                Source = "/billing",
                OccurredAt = new DateTime(2026, 8, 31, 23, 57, 0, DateTimeKind.Utc),
            });

            var deliveries = Receiver(factory.ExecutionServices).Deliveries.ToArray();
            Assert.Equal(2, deliveries.Length);
            Assert.Equal(payload, deliveries[0].Delivery.Content.Bytes.ToArray());
            Assert.Equal(payload, deliveries[1].Delivery.Content.Bytes.ToArray());
            Assert.All(deliveries, d => Assert.Equal("pushSubscriptions/wire-ok", d.Delivery.Endpoint.Reference));
            Assert.All(deliveries, d => Assert.Equal(PushPriority.Normal, d.Delivery.Options.Priority));
            Assert.All(deliveries, d => {
                Assert.Equal("payments/payment-17", d.Delivery.Subject);
                Assert.Equal("payment.authorized", d.Delivery.Topic);
                Assert.Equal("/billing", d.Delivery.Source);
                Assert.Equal(new DateTimeOffset(2026, 8, 31, 23, 57, 0, TimeSpan.Zero), d.Delivery.OccurredAt);
            });
            Assert.Equal(PushWireMode.Immediate, result.Requested);
            Assert.Equal(PushWireMode.Immediate, result.Actual);
            Assert.Equal(TransportStatus.Accepted, result.Report!.Outcomes.Single(o => o.Endpoint!.Provider == "ok").Status);
            Assert.Equal(TransportStatus.TransientFailure, result.Report!.Outcomes.Single(o => o.Endpoint!.Provider == "later").Status);
            if (factory.IsRemote) {
                Assert.Empty(Receiver(factory.Services).Deliveries);
                Assert.Equal(2, factory.Broker!.Requests.Count);
            }
        });
    }

    [Fact]
    public async Task Preserve_Ordinal_Custom_Target_Keys_Null_And_Empty_And_Reject_Repeated_Keys() {
        var targets = new ParameterTargets();
        using var factory = new Factory(services => services.AddKeyedSingleton<IPushTargetResolver>(("ok", "merchant"), targets));
        using var http = Http(factory);
        using var httpResult = await http.PostAsync("/v1/push/subscriptions:send", Json("""
            {"id":"params-http","mode":"immediate","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
             "target":{"kind":"custom","custom_kind":"merchant","params":{"merchantId":"a","merchant_id":"b","none":null,"empty":""}}}
            """));
        httpResult.EnsureSuccessStatusCode();
        using var grpc = Grpc(factory, http);
        var command = new SendPushCommand {
            Id = "params-grpc", Mode = PushWireMode.Immediate,
            Content = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
            Target = new() { Kind = PushTargetKind.Custom, CustomKind = "merchant", Params = [
                new() { Key = "merchantId", Value = "a" }, new() { Key = "merchant_id", Value = "b" },
                new() { Key = "none" }, new() { Key = "empty", Value = "" },
            ] },
        };
        var result = await grpc.SendAsync(command);
        Assert.Equal("merchants/a/b", Assert.Single(result.Report!.Outcomes).Endpoint!.Reference);
        Assert.Equal(2, targets.Arrivals.Count);
        Assert.All(targets.Arrivals, target => {
            Assert.Equal(4, target.Params.Count);
            Assert.Null(target.Params["none"]);
            Assert.Equal("", target.Params["empty"]);
        });
        Assert.All(Receiver(factory).Deliveries, attempt => Assert.Equal("merchants/a/b", attempt.Delivery.Endpoint.Reference));

        command.Target!.Params.Add(new() { Key = "merchantId", Value = "duplicate" });
        var error = await Assert.ThrowsAsync<RpcException>(() => grpc.SendAsync(command));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.Equal(2, Receiver(factory).Deliveries.Count);
    }

    private sealed class ParameterTargets : IPushTargetResolver
    {
        private readonly Guid _version = Guid.NewGuid();
        public List<CustomTarget> Arrivals { get; } = [];

        public ValueTask<IReadOnlyList<PushEndpoint>> ResolveAsync(PushTarget target, CancellationToken ct = default) {
            var custom = Assert.IsType<CustomTarget>(target);
            Arrivals.Add(custom);
            return ValueTask.FromResult<IReadOnlyList<PushEndpoint>>([new("ok",
                $"merchants/{custom.Params["merchantId"]}/{custom.Params["merchant_id"]}", _version)]);
        }

        public ValueTask<TransportStatus?> CheckAsync(PushEndpoint endpoint, CancellationToken ct = default) =>
            ValueTask.FromResult<TransportStatus?>(null);
    }

    [Fact]
    public async Task Send_By_Reflected_Shape_Preserves_Json_And_Rejects_Each_Invalid_Field_Before_Delivery() {
        using var factory = new Factory();
        using var http = Http(factory);
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var invoker = channel.CreateCallInvoker();
        var service = await ReflectionClient.Discover(invoker, PushGrpcModel.ServiceName);
        var send = service.Methods.Single(method => method.Name == "Send");
        var options = send.InputType.FindFieldByName("Options").MessageType;
        Assert.Equal("google.protobuf.Duration", options.FindFieldByName("TimeToLive").MessageType.FullName);
        Assert.True(options.FindFieldByName("Priority").HasPresence);
        var priority = EnumValue(options, "Priority", "Low");
        var immediate = EnumValue(send.InputType, "Mode", "Immediate");
        var recipient = EnumValue(send.InputType.FindFieldByName("Target").MessageType, "Kind", "Recipient");
        var payload = """{"items":[1,null,{"nested":true}]}"""u8.ToArray();

        var report = (Dictionary<string, List<object>>)Assert.Single((await Send("refl-1", recipient, 234567800))["Report"]);
        var outcome = (Dictionary<string, List<object>>)Assert.Single(report["Outcomes"]);
        var endpoint = (Dictionary<string, List<object>>)Assert.Single(outcome["Endpoint"]);
        Assert.Equal("ok", Assert.Single(endpoint["Provider"]));
        Assert.Equal("pushSubscriptions/wire-ok", Assert.Single(endpoint["Reference"]));
        Assert.Equal((int)TransportStatus.Accepted, outcome.TryGetValue("Status", out var statuses) ? Assert.Single(statuses) : 0);
        var delivery = Assert.Single(Receiver(factory).Deliveries).Delivery;
        Assert.Equal(("payments/refl-1", "pushSubscriptions/wire-ok", PushPriority.Low, TimeSpan.FromTicks(52345678)),
            (delivery.Subject, delivery.Endpoint.Reference, delivery.Options.Priority, delivery.Options.TimeToLive));
        Assert.Equal(payload, delivery.Content.Bytes.ToArray());

        var invalidTarget = await Assert.ThrowsAsync<RpcException>(() => Send("bad-target", 777, 234567800));
        Assert.Equal(StatusCode.InvalidArgument, invalidTarget.StatusCode);
        var invalidDuration = await Assert.ThrowsAsync<RpcException>(() => Send("bad-duration", recipient, 1));
        Assert.Equal(StatusCode.InvalidArgument, invalidDuration.StatusCode);
        Assert.Equal("refl-1", Assert.Single(Receiver(factory).Deliveries).Delivery.NotificationId);

        async Task<Dictionary<string, List<object>>> Send(string id, int target, int nanos) {
            using var call = invoker.AsyncUnaryCall(ReflectionClient.Method(send), null, new(deadline: DateTime.UtcNow.AddSeconds(10)),
                ReflectionClient.Encode(send.InputType, new Dictionary<string, object?> {
                    ["Id"] = id,
                    ["Mode"] = immediate,
                    ["Content"] = new Dictionary<string, object?> {
                        ["Contract"] = PushConstants.Content.Json,
                        ["MediaType"] = PushConstants.MediaTypes.Json,
                        ["Bytes"] = payload,
                    },
                    ["Target"] = new Dictionary<string, object?> { ["Kind"] = target, ["Subject"] = WireBindings.Owner },
                    ["Options"] = new Dictionary<string, object?> {
                        ["Priority"] = priority,
                        ["TimeToLive"] = new Dictionary<string, object?> { ["seconds"] = 5L, ["nanos"] = nanos },
                    },
                    ["Subject"] = "payments/refl-1",
                }));
            return ReflectionClient.Decode(send.OutputType, await call.ResponseAsync);
        }

        static int EnumValue(Google.Protobuf.Reflection.MessageDescriptor descriptor, string field, string name) =>
            descriptor.FindFieldByName(field).EnumType.Values.Single(value => value.Name.EndsWith("_" + name, StringComparison.Ordinal)).Number;
    }

    public static IEnumerable<object[]> PositiveDurations() {
        foreach (var ticks in new[] { 10_000_000L, 12_345_678L, 300_000_000L }) yield return [ticks];
    }

    [Theory]
    [MemberData(nameof(PositiveDurations))]
    public async Task Preserve_Exact_Duration_And_Explicit_Low_Priority(long ticks) {
        using var factory = new Factory();
        using var http    = Http(factory);
        var duration      = TimeSpan.FromTicks(ticks);

        var response = await http.PostAsync("/v1/push/subscriptions:send", Json(JsonSerializer.Serialize(new {
            id        = "dur-http",
            mode      = "immediate",
            content   = new { contract = PushConstants.Content.Bytes, media_type = PushConstants.MediaTypes.OctetStream, bytes = Convert.ToBase64String([1]) },
            target    = new { kind = "broadcast" },
            options   = new { priority = "low", time_to_live = duration, collapse_key = "collapse", dedup_id = "dedup" },
        })));
        response.EnsureSuccessStatusCode();

        var command = new SendPushCommand {
            Id        = "dur-grpc",
            Mode      = PushWireMode.Immediate,
            Content   = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
            Target    = new() { Kind = PushTargetKind.Broadcast },
            Options   = new() { Priority = PushPriority.Low, TimeToLive = duration, CollapseKey = "collapse", DedupId = "dedup" },
        };
        using var stream = new MemoryStream();
        var model        = factory.Services.GetRequiredService<PushGrpcModel>().Model;
        model.Serialize(stream, command);
        stream.Position = 0;
        var roundTrip = model.Deserialize<SendPushCommand>(stream);
        Assert.Equal(duration, roundTrip.Options!.TimeToLive);
        Assert.Equal(PushPriority.Low, roundTrip.Options.Priority);

        using var grpc = Grpc(factory, http);
        await grpc.SendAsync(roundTrip);

        var deliveries = Receiver(factory).Deliveries.ToArray();
        Assert.Equal(2, deliveries.Length);
        Assert.All(deliveries, d => {
            Assert.Equal(duration, d.Delivery.Options.TimeToLive);
            Assert.Equal(PushPriority.Low, d.Delivery.Options.Priority);
            Assert.Equal("collapse", d.Delivery.Options.CollapseKey);
            Assert.Equal("dedup", d.Delivery.Options.DedupId);
        });

        var descriptor = factory.Services.GetServices<IGrpcServiceDescriptorContributor>()
            .SelectMany(contributor => contributor.GetServiceDescriptors(factory.Services))
            .Single(service => service.FullName == PushGrpcModel.ServiceName);
        var send    = descriptor.Methods.Single(method => method.Name == "Send");
        var options = send.InputType.FindFieldByName("Options").MessageType;
        Assert.Equal("google.protobuf.Duration", options.FindFieldByName("TimeToLive").MessageType.FullName);
        Assert.True(options.FindFieldByName("Priority").HasPresence);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("orders.paid")]
    [InlineData("")]
    [InlineData(" \t")]
    public async Task Both_Transports_Keep_Optional_Topic_And_Reject_Explicit_Whitespace(string? topic) {
        using var factory = new Factory();
        using var http = Http(factory);
        var target = new Dictionary<string, string> { ["kind"] = "recipient", ["subject"] = WireBindings.Owner };
        if (topic is not null) target.Add("topic", topic);

        var request = new {
            id = "topic-http",
            mode = "immediate",
            content = new { contract = PushConstants.Content.Bytes, media_type = PushConstants.MediaTypes.OctetStream, bytes = "AQ==" },
            target,
        };
        using var response = await http.PostAsync("/v1/push/subscriptions:send", Json(JsonSerializer.Serialize(request)));
        using var grpc = Grpc(factory, http);
        var command = new SendPushCommand {
            Id = "topic-grpc", Mode = PushWireMode.Immediate,
            Content = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
            Target = new() { Kind = PushTargetKind.Recipient, Subject = WireBindings.Owner, Topic = topic },
        };
        if (topic is not null && string.IsNullOrWhiteSpace(topic)) {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await Assert.ThrowsAsync<RpcException>(() => grpc.SendAsync(command));
            Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
            Assert.Empty(Receiver(factory).Deliveries);
            return;
        }

        response.EnsureSuccessStatusCode();
        var result = await grpc.SendAsync(command);
        Assert.Contains(result.Report!.Outcomes, outcome => outcome.Endpoint?.Reference == "pushSubscriptions/wire-ok"
                                                        && outcome.Status == TransportStatus.Accepted);
        Assert.Collection(Receiver(factory).Deliveries,
            attempt => Assert.Equal(("topic-http", topic), (attempt.Delivery.NotificationId, attempt.Delivery.Topic)),
            attempt => Assert.Equal(("topic-grpc", topic), (attempt.Delivery.NotificationId, attempt.Delivery.Topic)));
    }

    [Fact]
    public async Task Default_An_Empty_Options_Message_To_Normal() {
        using var factory = new Factory();
        using var http    = Http(factory);
        (await http.PostAsync("/v1/push/subscriptions:send", Json("""
            {"id":"opt-http","mode":"immediate","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
             "target":{"kind":"broadcast"},"options":{}}
            """))).EnsureSuccessStatusCode();

        using var grpc = Grpc(factory, http);
        await grpc.SendAsync(new() {
            Id        = "opt-grpc",
            Mode      = PushWireMode.Immediate,
            Content   = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
            Target    = new() { Kind = PushTargetKind.Broadcast },
            Options   = new(),
        });

        var inputs = Receiver(factory).Deliveries.ToArray();
        Assert.Equal(2, inputs.Length);
        Assert.All(inputs, d => Assert.Equal(PushPriority.Normal, d.Delivery.Options.Priority));
    }

    [Fact]
    public async Task Reject_Undefined_Priority_Unspecified_Mode_And_Out_Of_Range_Duration_Without_Sending() {
        using var factory = new Factory();
        using var http    = Http(factory);

        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync("/v1/push/subscriptions:send", Json("""
            {"id":"bad-prio","mode":"immediate","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
             "target":{"kind":"broadcast"},"options":{"priority":999}}
            """))).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync("/v1/push/subscriptions:send", Json("""
            {"id":"bad-dur","mode":"immediate","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
             "target":{"kind":"broadcast"},"options":{"time_to_live":"10675199.02:48:05.4775808"}}
            """))).StatusCode);

        using var grpc = Grpc(factory, http);
        var badPrio = await Assert.ThrowsAsync<RpcException>(() => grpc.SendAsync(new() {
            Id = "bad-prio", Mode = PushWireMode.Immediate,
            Content = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
            Target  = new() { Kind = PushTargetKind.Broadcast },
            Options = new() { Priority = (PushPriority)999 },
        }));
        Assert.Equal(StatusCode.InvalidArgument, badPrio.StatusCode);

        var unspecMode = await Assert.ThrowsAsync<RpcException>(() => grpc.SendAsync(new() {
            Id = "bad-mode", Mode = PushWireMode.Unspecified,
            Content = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
            Target  = new() { Kind = PushTargetKind.Broadcast },
        }));
        Assert.Equal(StatusCode.InvalidArgument, unspecMode.StatusCode);

        Assert.Empty(Receiver(factory).Deliveries);
    }

    [Theory]
    [InlineData(0L, 1)]
    [InlineData(0L, 1000000000)]
    [InlineData(1L, -100)]
    [InlineData(-1L, 100)]
    [InlineData(long.MaxValue, 0)]
    [InlineData(922337203685L, 477580800)]
    [InlineData(-922337203685L, -477580900)]
    public async Task Reject_Lossy_Or_Malformed_Duration_Before_Delivery(long seconds, int nanos) {
        using var factory = new Factory();
        using var http    = Http(factory);
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var model         = factory.Services.GetRequiredService<PushGrpcModel>();
        var method        = new Method<byte[], SendPushResult>(
            MethodType.Unary, PushGrpcModel.ServiceName, "Send",
            Marshallers.Create<byte[]>(b => b, b => b), model.Marshaller<SendPushResult>());

        var raw   = BuildRawCommandWithOptions(model, EncodeDurationOption(seconds, nanos));
        var error = await Assert.ThrowsAsync<RpcException>(() => channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(), raw).ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.Contains(error.Trailers, t => t.Key == "grpc-status-details-bin");
        Assert.Empty(Receiver(factory).Deliveries);
    }

    [Fact]
    public async Task Merge_Repeated_Duration_Fields_And_Reject_Invalid_Final_Merged_Duration() {
        using var factory = new Factory();
        using var http    = Http(factory);
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var model         = factory.Services.GetRequiredService<PushGrpcModel>();
        var method        = new Method<byte[], SendPushResult>(
            MethodType.Unary, PushGrpcModel.ServiceName, "Send",
            Marshallers.Create<byte[]>(b => b, b => b), model.Marshaller<SendPushResult>());

        // Merge two repeated Duration fields inside Options: seconds=2 + nanos=100 -> 20_000_001 ticks.
        var mergedValid = BuildRawCommandWithOptions(model, [
            EncodeDurationChunk(seconds: 2, nanos: null),
            EncodeDurationChunk(seconds: null, nanos: 100),
        ]);
        var res = await channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(), mergedValid).ResponseAsync;
        Assert.Equal(TransportStatus.Accepted, Assert.Single(res.Report!.Outcomes).Status);
        var delivery = Assert.Single(Receiver(factory).Deliveries);
        Assert.Equal(20_000_001L, delivery.Delivery.Options.TimeToLive!.Value.Ticks);

        // Merge seconds=1 + nanos=1 (sub-tick invalid) -> InvalidArgument before delivery!
        var mergedInvalid = BuildRawCommandWithOptions(model, [
            EncodeDurationChunk(seconds: 1, nanos: null),
            EncodeDurationChunk(seconds: null, nanos: 1),
        ]);
        var error = await Assert.ThrowsAsync<RpcException>(() => channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(), mergedInvalid).ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.Single(Receiver(factory).Deliveries);
    }

    [Theory]
    [InlineData(PushGrpcDispatchMode.Default)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter)]
    public async Task Share_Subscription_State_And_Owner_Isolation_Across_Transports(PushGrpcDispatchMode dispatchMode) {
        var factory = new PushGrpcDispatchFactory(dispatchMode);
        await factory.RunAsync(async unusedToken => {
            const string permissions = "push.subscriptions.create,push.subscriptions.get,push.subscriptions.delete";
            using var alice = Http(factory, "users/alice", permissions);
            using var bob   = Http(factory, "users/bob", permissions);

            var response = await alice.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"secret","metadata":{"label":"hidden"}}"""));
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("secret", text);
            Assert.DoesNotContain("hidden", text);
            using var created = JsonDocument.Parse(text);

            using var aliceGrpc = Grpc(factory, alice);
            var row = Assert.Single((await aliceGrpc.ListAsync(new())).Subscriptions);
            Assert.Equal(created.RootElement.GetProperty("uid").GetString(), row.Uid);
            Assert.Equal(created.RootElement.GetProperty("canonical_name").GetString(), row.CanonicalName);
            Assert.Equal(created.RootElement.GetProperty("binding_version").GetString(), row.BindingVersion);

            using var bobGrpc = Grpc(factory, bob);
            Assert.Empty((await bobGrpc.ListAsync(new())).Subscriptions);
            var revoke = new DeletePushSubscriptionCommand {
                Subscription = row.CanonicalName, BindingVersion = row.BindingVersion, Timestamp = row.Timestamp,
            };
            await bobGrpc.DeleteAsync(revoke);
            Assert.Single((await aliceGrpc.ListAsync(new())).Subscriptions);

            await aliceGrpc.DeleteAsync(revoke);
            using var list = JsonDocument.Parse(await (await alice.GetAsync("/v1/push/subscriptions")).Content.ReadAsStringAsync());
            Assert.Equal(0, list.RootElement.GetProperty("subscriptions").GetArrayLength());
        });
    }

    private static byte[] EncodeDurationOption(long seconds, int nanos) {
        using var duration = new MemoryStream();
        using (var output = new CodedOutputStream(duration, true)) {
            output.WriteTag(1, WireFormat.WireType.Varint); output.WriteInt64(seconds);
            output.WriteTag(2, WireFormat.WireType.Varint); output.WriteInt32(nanos);
        }

        using var options = new MemoryStream();
        using (var output = new CodedOutputStream(options, true)) {
            output.WriteTag(2, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(duration.ToArray()));
        }

        return options.ToArray();
    }

    private static byte[] EncodeDurationChunk(long? seconds, int? nanos) {
        using var duration = new MemoryStream();
        using (var output = new CodedOutputStream(duration, true)) {
            if (seconds is { } s) { output.WriteTag(1, WireFormat.WireType.Varint); output.WriteInt64(s); }
            if (nanos is { } n) { output.WriteTag(2, WireFormat.WireType.Varint); output.WriteInt32(n); }
        }

        using var options = new MemoryStream();
        using (var output = new CodedOutputStream(options, true)) {
            output.WriteTag(2, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(duration.ToArray()));
        }

        return options.ToArray();
    }

    private static byte[] BuildRawCommandWithOptions(PushGrpcModel model, params byte[][] optionPayloads) {
        var baseCmd = new SendPushCommand {
            Id        = "raw-dur",
            Mode      = PushWireMode.Immediate,
            Content   = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
            Target    = new() { Kind = PushTargetKind.Broadcast },
        };
        using var ms = new MemoryStream();
        model.Model.Serialize(ms, baseCmd);
        using (var output = new CodedOutputStream(ms, true)) {
            foreach (var opt in optionPayloads) {
                // SendPushCommand field 7 is Options.
                output.WriteTag(7, WireFormat.WireType.LengthDelimited);
                output.WriteBytes(ByteString.CopyFrom(opt));
            }
        }

        return ms.ToArray();
    }
}
