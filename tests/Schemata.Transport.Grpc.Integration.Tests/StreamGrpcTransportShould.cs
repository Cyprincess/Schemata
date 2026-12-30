using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using ProtoBuf;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Meta;
using Schemata.Dispatch;
using Schemata.Tests.Streams;
using Schemata.Transport.Grpc;
using Xunit;
using static Schemata.Transport.Grpc.Proto.SchemataProtoModelConfigurator;

namespace Schemata.Transport.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class StreamGrpcTransportShould : IAsyncLifetime
{
    private static readonly Method<StreamProbeRequest, StreamProbeItem> Probe = CreateMethod();

    private readonly WebApplication _app;

    public StreamGrpcTransportShould() {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.Protocols = HttpProtocols.Http2));
        builder.Services.AddSingleton<StreamProbeState>();
        builder.Services.AddScoped<StreamScopeProbe>();
        builder.Services.AddScoped<IStreamRequestHandler<StreamProbeRequest, StreamProbeItem>, StreamProbeHandler>();
        builder.Services.AddSchemataStreams();
        builder.Services.AddSchemataGrpcStream<StreamProbeRequest, StreamProbeItem>("schemata.StreamService", "Probe");
        _app = builder.Build();
        _app.MapSchemataGrpcStream<StreamProbeRequest, StreamProbeItem>();
    }

    public async Task InitializeAsync() {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _app.StartAsync(deadline.Token);
    }

    public Task DisposeAsync() => _app.DisposeAsync().AsTask();

    private GrpcChannel CreateChannel() {
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return GrpcChannel.ForAddress(address, new() { HttpHandler = new SocketsHttpHandler { UseProxy = false } });
    }

    [Fact]
    public async Task Deliver_Items_Incrementally_And_Release_Scope_On_Cancellation() {
        var state = _app.Services.GetRequiredService<StreamProbeState>();
        var id = Guid.NewGuid().ToString("n");
        using var channel = CreateChannel();
        using var call = channel.CreateCallInvoker()
            .AsyncServerStreamingCall(Probe, null, new(deadline: DateTime.UtcNow.AddSeconds(10)), new() { Id = id });
        Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal(1, call.ResponseStream.Current.Value);
        Assert.False(state.End(id).Task.IsCompleted);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var move = call.ResponseStream.MoveNext(cancellation.Token);
        Assert.False(move.IsCompleted);
        call.Dispose();
        await state.End(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        await state.ScopeEnd(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, state.ScopeDisposals[id]);
        Assert.Equal(StatusCode.Cancelled, (await Assert.ThrowsAsync<RpcException>(async () => await move)).StatusCode);
    }

    [Fact]
    public async Task Complete_Both_Items_When_The_Producer_Finishes() {
        var state = _app.Services.GetRequiredService<StreamProbeState>();
        var id = Guid.NewGuid().ToString("n");
        using var channel = CreateChannel();
        using var call = channel.CreateCallInvoker()
            .AsyncServerStreamingCall(Probe, null, new(deadline: DateTime.UtcNow.AddSeconds(10)), new() { Id = id });
        Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal(1, call.ResponseStream.Current.Value);
        state.Gate(id).TrySetResult();
        Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal(2, call.ResponseStream.Current.Value);
        Assert.False(await call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.True(state.End(id).Task.IsCompleted);
        Assert.Equal(StatusCode.OK, call.GetStatus().StatusCode);
        await state.ScopeEnd(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, state.ScopeDisposals[id]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preserve_Failure_Status_And_Dispose_Scope_Once(bool afterOutput) {
        var state = _app.Services.GetRequiredService<StreamProbeState>();
        var id = Guid.NewGuid().ToString("n");
        using var channel = CreateChannel();
        using var call = channel.CreateCallInvoker().AsyncServerStreamingCall(Probe, null, new(deadline: DateTime.UtcNow.AddSeconds(10)),
            new() { Id = id, FailBefore = !afterOutput, FailAfter = afterOutput });
        if (afterOutput) {
            Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
            Assert.Equal(1, call.ResponseStream.Current.Value);
            state.Gate(id).TrySetResult();
        }
        var error = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.Equal((int)StatusCode.InvalidArgument, Google.Rpc.Status.Parser.ParseFrom(error.Trailers.GetValueBytes("grpc-status-details-bin")).Code);
        await state.ScopeEnd(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, state.ScopeDisposals[id]);
    }

    private static Method<StreamProbeRequest, StreamProbeItem> CreateMethod() {
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        ConfigureType(model, typeof(StreamProbeRequest));
        ConfigureType(model, typeof(StreamProbeItem));
        return new(MethodType.ServerStreaming, "schemata.StreamService", "Probe",
            GrpcMarshallers.Create<StreamProbeRequest>(model), GrpcMarshallers.Create<StreamProbeItem>(model));
    }
}
