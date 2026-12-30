using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Models;
using Schemata.Tests.Fixtures;
using Xunit;

namespace Schemata.Transport.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class StreamDescriptorContributorShould
{
    private const string Service = "schemata.StreamService";
    private const string Reflection = "grpc.reflection.v1alpha.ServerReflection";
    private const string PushService = "schemata.push.v1.PushControl";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discover_And_Invoke_Only_Mapped_Services_Across_Models(bool mapPush) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            endpoint => endpoint.Protocols = HttpProtocols.Http2));
        builder.Services.AddSchemataGrpcStream<ProbeRequest, ProbeItem>(Service, "Probe");
        builder.Services.AddSchemataGrpcStream<AlternateRequest, ProbeItem>(Service, "Alternate");
        builder.Services.AddSchemataGrpcStream<UnmappedRequest, ProbeItem>(Service, "Unmapped");
        builder.Services.AddSchemataGrpcStream<OtherRequest, ProbeItem>("schemata.UnmappedService", "Probe");
        builder.Services.AddScoped<IStreamRequestHandler<ProbeRequest, ProbeItem>, ProbeHandler>();
        builder.Services.AddScoped<IStreamRequestHandler<AlternateRequest, ProbeItem>, AlternateHandler>();
        builder.Services.AddSchemataStreams();
        builder.Services.AddSchemataPushGrpc();
        var dispatcher = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        dispatcher.Setup(value => value.SendAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(
                It.Is<ListPushControlRequest>(request => request.PageToken == "cursor"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PushSubscriptionPage<PushSubscriptionInfo>([], "next-cursor"));
        builder.Services.AddSingleton(dispatcher.Object);

        await using var app = builder.Build();
        app.MapSchemataGrpcStream<ProbeRequest, ProbeItem>();
        app.MapSchemataGrpcStream<AlternateRequest, ProbeItem>();
        if (mapPush) app.MapSchemataPushGrpc();
        app.MapGrpcService<ReflectionServiceImpl>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await app.StartAsync(deadline.Token);

        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var channel = GrpcChannel.ForAddress(address, new() { HttpHandler = new SocketsHttpHandler { UseProxy = false } });
        var invoker = channel.CreateCallInvoker();
        var reflected = Assert.Single((await ReflectionClient.Discover(invoker, Reflection)).Methods);
        Assert.Equal("grpc.reflection.v1alpha.ServerReflectionRequest", reflected.InputType.FullName);
        using var discovery = invoker.AsyncDuplexStreamingCall(ReflectionClient.Method(reflected), null, new(cancellationToken: deadline.Token));
        await discovery.RequestStream.WriteAsync(ReflectionClient.Encode(reflected.InputType,
            new Dictionary<string, object?> { ["list_services"] = "" }));
        await discovery.RequestStream.CompleteAsync();
        Assert.True(await discovery.ResponseStream.MoveNext(deadline.Token));
        var response = ReflectionClient.Decode(reflected.OutputType, discovery.ResponseStream.Current);
        var listing = (Dictionary<string, List<object>>)Assert.Single(response["list_services_response"]);
        string[] expectedServices = mapPush ? [Reflection, Service, PushService] : [Reflection, Service];
        Assert.Equal(expectedServices, listing["service"].Cast<Dictionary<string, List<object>>>()
            .Select(item => Assert.IsType<string>(Assert.Single(item["name"]))).OrderBy(name => name, StringComparer.Ordinal));
        Assert.False(await discovery.ResponseStream.MoveNext(deadline.Token));

        if (mapPush) {
            var push = await ReflectionClient.Discover(invoker, PushService);
            var list = Assert.Single(push.Methods, method => method.Name == "List");
            using var call = invoker.AsyncUnaryCall(ReflectionClient.Method(list), null, new(cancellationToken: deadline.Token),
                ReflectionClient.Encode(list.InputType, new Dictionary<string, object?> { ["PageToken"] = "cursor" }));
            var page = ReflectionClient.Decode(list.OutputType, await call.ResponseAsync);
            Assert.Equal("next-cursor", Assert.Single(page["NextPageToken"]));
        } else {
            using var lookup = invoker.AsyncDuplexStreamingCall(ReflectionClient.Method(reflected), null, new(cancellationToken: deadline.Token));
            await lookup.RequestStream.WriteAsync(ReflectionClient.Encode(reflected.InputType,
                new Dictionary<string, object?> { ["file_containing_symbol"] = PushService }));
            await lookup.RequestStream.CompleteAsync();
            Assert.True(await lookup.ResponseStream.MoveNext(deadline.Token));
            var missing = ReflectionClient.Decode(reflected.OutputType, lookup.ResponseStream.Current);
            var errorResponse = Assert.IsType<Dictionary<string, List<object>>>(Assert.Single(missing["error_response"]));
            Assert.Equal((int)StatusCode.NotFound, Assert.Single(errorResponse["error_code"]));
        }

        var service = await ReflectionClient.Discover(invoker, Service);
        Assert.Equal("schemata", service.File.Package);
        Assert.Collection(service.Methods.OrderBy(method => method.Name, StringComparer.Ordinal),
            method => Assert.Equal("Alternate", method.Name), method => Assert.Equal("Probe", method.Name));
        var alternate = service.Methods.Single(method => method.Name == "Alternate");
        var probe = service.Methods.Single(method => method.Name == "Probe");
        Assert.NotEqual(alternate.InputType, probe.InputType);
        Assert.Equal(alternate.OutputType, probe.OutputType);

        await ReadAsync(alternate, "offset", 7, 107);
        await ReadAsync(probe, "value", 37, 37);
        using var rejected = invoker.AsyncServerStreamingCall(ReflectionClient.Method(probe), null, new(cancellationToken: deadline.Token),
            ReflectionClient.Encode(probe.InputType, new Dictionary<string, object?> { ["value"] = -1 }));
        var error = await Assert.ThrowsAsync<RpcException>(() => rejected.ResponseStream.MoveNext(deadline.Token));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.Single(error.Trailers, trailer => trailer.Key == "grpc-status-details-bin");

        async Task ReadAsync(MethodDescriptor method, string field, int input, int expected) {
            using var call = invoker.AsyncServerStreamingCall(ReflectionClient.Method(method), null, new(cancellationToken: deadline.Token),
                ReflectionClient.Encode(method.InputType, new Dictionary<string, object?> { [field] = input }));
            Assert.True(await call.ResponseStream.MoveNext(deadline.Token));
            var value = method.OutputType.FindFieldByName("value");
            Assert.Equal(FieldType.Int32, value.FieldType);
            using var frame = new CodedInputStream(call.ResponseStream.Current);
            Assert.Equal(WireFormat.MakeTag(value.FieldNumber, WireFormat.WireType.Varint), frame.ReadTag());
            Assert.Equal(expected, frame.ReadInt32());
            Assert.True(frame.IsAtEnd);
            Assert.False(await call.ResponseStream.MoveNext(deadline.Token));
            Assert.Equal(StatusCode.OK, call.GetStatus().StatusCode);
        }
    }

    public sealed class ProbeRequest : IStreamRequest<ProbeItem> { public int Value { get; set; } }
    public sealed class AlternateRequest : IStreamRequest<ProbeItem> { public int Offset { get; set; } }
    public sealed class UnmappedRequest : IStreamRequest<ProbeItem>;
    public sealed class OtherRequest : IStreamRequest<ProbeItem>;
    public sealed class ProbeItem { public int Value { get; set; } }

    private sealed class ProbeHandler : IStreamRequestHandler<ProbeRequest, ProbeItem>
    {
        public async IAsyncEnumerable<ProbeItem> HandleAsync(ProbeRequest request, StreamExecutionContext context,
            [EnumeratorCancellation] CancellationToken ct = default) {
            if (request.Value < 0) throw new InvalidArgumentException();
            yield return new() { Value = request.Value };
            await Task.CompletedTask;
        }
    }

    private sealed class AlternateHandler : IStreamRequestHandler<AlternateRequest, ProbeItem>
    {
        public async IAsyncEnumerable<ProbeItem> HandleAsync(AlternateRequest request, StreamExecutionContext context,
            [EnumeratorCancellation] CancellationToken ct = default) {
            yield return new() { Value = request.Offset + 100 };
            await Task.CompletedTask;
        }
    }
}
