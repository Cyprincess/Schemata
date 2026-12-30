using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Tests.Streams;
using Xunit;

namespace Schemata.Transport.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class StreamHttpTransportShould
{

    private static StringContent Body(string id, bool failBefore = false, bool failAfter = false, bool failDispose = false) => new(
        $$"""{"id":"{{id}}","fail_before":{{failBefore.ToString().ToLowerInvariant()}},"fail_after":{{failAfter.ToString().ToLowerInvariant()}},"fail_dispose":{{failDispose.ToString().ToLowerInvariant()}}}""",
        System.Text.Encoding.UTF8, "application/json");


    [Fact]
    public async Task Deliver_First_Item_Before_Producer_Completes_As_Single_Line_Frames() {
        await using var app = await CreateHostAsync(useErrorHandler: true);
        var state = app.Services.GetRequiredService<StreamProbeState>();
        var id = Guid.NewGuid().ToString("n");
        using var client = app.GetTestClient();
        using var response = await client.SendAsync(new(HttpMethod.Post, "/v1/streams:probe") {
            Content = Body(id),
        }, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new System.IO.StreamReader(stream);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try {
            var first = await reader.ReadLineAsync(cancellation.Token);
            var item = JsonSerializer.Deserialize<JsonElement>(first!);
            Assert.Equal(1, item.GetProperty("item").GetProperty("value").GetInt32());
            Assert.False(state.End(id).Task.IsCompleted);
        } finally {
            state.Gate(id).TrySetResult();
        }
        var second = await reader.ReadLineAsync(cancellation.Token);
        Assert.Equal(2, JsonSerializer.Deserialize<JsonElement>(second!).GetProperty("item").GetProperty("value").GetInt32());
        var complete = await reader.ReadLineAsync(cancellation.Token);
        Assert.True(JsonSerializer.Deserialize<JsonElement>(complete!).TryGetProperty("complete", out var done) && done.GetBoolean());
        Assert.Null(await reader.ReadLineAsync(cancellation.Token));
        await state.ScopeEnd(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, state.ScopeDisposals[id]);
    }

    [Fact]
    public async Task Reject_Before_Output_With_Structured_Error_Status() {
        await using var app = await CreateHostAsync(useErrorHandler: true);
        using var client = app.GetTestClient();
        client.Timeout = TimeSpan.FromSeconds(15);
        var id = Guid.NewGuid().ToString("n");
        var state = app.Services.GetRequiredService<StreamProbeState>();
        using var response = await client.PostAsync("/v1/streams:probe", Body(id, failBefore: true));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.NotEqual("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("INVALID_ARGUMENT", body.RootElement.GetProperty("error").GetProperty("status").GetString());
        Assert.False(body.RootElement.TryGetProperty("item", out _));
        await state.ScopeEnd(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, state.ScopeDisposals[id]);
    }

    [Fact]
    public async Task Signal_Terminal_Error_After_Output_Started() {
        await using var app = await CreateHostAsync(useErrorHandler: true);
        var state = app.Services.GetRequiredService<StreamProbeState>();
        var id = Guid.NewGuid().ToString("n");
        using var client = app.GetTestClient();
        using var response = await client.SendAsync(new(HttpMethod.Post, "/v1/streams:probe") {
            Content = Body(id, failAfter: true),
        }, HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new System.IO.StreamReader(stream);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try {
            var first = await reader.ReadLineAsync(deadline.Token);
            Assert.Equal(1, JsonSerializer.Deserialize<JsonElement>(first!).GetProperty("item").GetProperty("value").GetInt32());
        } finally {
            state.Gate(id).TrySetResult();
        }
        var terminal = JsonSerializer.Deserialize<JsonElement>((await reader.ReadLineAsync(deadline.Token))!);
        Assert.Equal("INVALID_ARGUMENT", terminal.GetProperty("error").GetProperty("status").GetString());
        Assert.False(terminal.TryGetProperty("complete", out _));
        Assert.Null(await reader.ReadLineAsync(deadline.Token));
        await state.ScopeEnd(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, state.ScopeDisposals[id]);
    }

    [Fact]
    public async Task Dispose_Enumeration_When_Client_Disconnects() {
        await using var app = await CreateHostAsync(useErrorHandler: true);
        var state = app.Services.GetRequiredService<StreamProbeState>();
        var id = Guid.NewGuid().ToString("n");
        using var client = app.GetTestClient();
        using var response = await client.SendAsync(new(HttpMethod.Post, "/v1/streams:probe") {
            Content = Body(id),
        }, HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new System.IO.StreamReader(stream);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = JsonSerializer.Deserialize<JsonElement>((await reader.ReadLineAsync(deadline.Token))!);
        Assert.Equal(1, first.GetProperty("item").GetProperty("value").GetInt32());
        response.Dispose();
        await state.End(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        await state.ScopeEnd(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, state.ScopeDisposals[id]);
    }


    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Dispose_The_Producer_Once_When_Its_Own_Disposal_Fails_After_Completion() {
        await using var app = await CreateHostAsync();
        var state = app.Services.GetRequiredService<StreamProbeState>();
        var id    = Guid.NewGuid().ToString("n");

        using var client    = app.GetTestClient();
        using var response  = await client.SendAsync(new(HttpMethod.Post, "/v1/streams:probe") {
            Content = Body(id, failDispose: true),
        }, HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader       = new StreamReader(stream);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try {
            var first = await reader.ReadLineAsync(deadline.Token);
            Assert.Equal(1, JsonSerializer.Deserialize<JsonElement>(first!).GetProperty("item").GetProperty("value").GetInt32());
        } finally {
            state.Gate(id).TrySetResult();
        }

        var second = await reader.ReadLineAsync(deadline.Token);
        Assert.Equal(2, JsonSerializer.Deserialize<JsonElement>(second!).GetProperty("item").GetProperty("value").GetInt32());

        var terminal = JsonSerializer.Deserialize<JsonElement>((await reader.ReadLineAsync(deadline.Token))!);
        Assert.Equal("INTERNAL", terminal.GetProperty("error").GetProperty("status").GetString());
        Assert.False(terminal.TryGetProperty("complete", out _));
        Assert.Null(await reader.ReadLineAsync(deadline.Token));

        await state.ScopeEnd(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, state.ScopeDisposals[id]);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Dispose_Suspended_Execution_Scope_When_Response_Write_Is_Cancelled() {
        var id = Guid.NewGuid().ToString("n");
        using var cancellation = new CancellationTokenSource();
        var output = new Mock<Stream>();
        output.SetupGet(stream => stream.CanWrite).Returns(true);
        output.Setup(stream => stream.WriteAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(() => {
                cancellation.Cancel();
                return ValueTask.FromCanceled(cancellation.Token);
            });
        var response = new Mock<IHttpResponseBodyFeature>();
        response.SetupGet(feature => feature.Stream).Returns(output.Object);
        response.Setup(feature => feature.StartAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var serverFailure = new TaskCompletionSource<OperationCanceledException>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await CreateHostAsync(configure: host => host.Use(async (context, next) => {
            context.RequestAborted = cancellation.Token;
            context.Features.Set(response.Object);
            try {
                await next(context);
            } catch (OperationCanceledException failure) {
                serverFailure.TrySetResult(failure);
                throw;
            }
        }));
        using var client = app.GetTestClient();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.PostAsync("/v1/streams:probe", Body(id)));
        Assert.Equal(cancellation.Token, (await serverFailure.Task.WaitAsync(TimeSpan.FromSeconds(10))).CancellationToken);
        var state = app.Services.GetRequiredService<StreamProbeState>();
        await state.ScopeEnd(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, state.ScopeDisposals[id]);
        Assert.False(state.Gate(id).Task.IsCompleted);
        output.Verify(stream => stream.WriteAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Keep_Enumeration_And_Scope_Disposal_Failures_When_Output_Never_Started() {
        await using var app = await CreateHostAsync();
        var state = app.Services.GetRequiredService<StreamProbeState>();
        var id    = Guid.NewGuid().ToString("n");

        using var client = app.GetTestClient();
        var aggregate = await Assert.ThrowsAsync<AggregateException>(() => client.SendAsync(new(HttpMethod.Post, "/v1/streams:probe") {
            Content = Body(id, failBefore: true, failDispose: true),
        }));

        Assert.Collection(aggregate.InnerExceptions,
            failure => Assert.IsType<InvalidArgumentException>(failure),
            failure => Assert.Equal("Scope disposal failed.", Assert.IsType<InvalidOperationException>(failure).Message));

        await state.ScopeEnd(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, state.ScopeDisposals[id]);
    }

    [Fact]
    public async Task Return_501_Before_Output_When_Stream_Dispatch_Is_Not_Installed() {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        await using var app = builder.Build();
        app.MapSchemataStream<StreamProbeRequest, StreamProbeItem>("/v1/streams:probe");
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.PostAsync("/v1/streams:probe", Body("unused"));
        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    private static async Task<WebApplication> CreateHostAsync(
        bool useErrorHandler = false, Action<WebApplication>? configure = null
    ) {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSchemataJsonSerializer();
        builder.Services.AddSingleton<StreamProbeState>();
        builder.Services.AddScoped<StreamScopeProbe>();
        builder.Services.AddScoped<IStreamRequestHandler<StreamProbeRequest, StreamProbeItem>, StreamProbeHandler>();
        builder.Services.AddSchemataStreams();
        var app = builder.Build();
        try {
            if (useErrorHandler) app.UseSchemataExceptionHandler();
            configure?.Invoke(app);
            app.MapSchemataStream<StreamProbeRequest, StreamProbeItem>("/v1/streams:probe");
            await app.StartAsync();
            return app;
        } catch {
            await app.DisposeAsync();
            throw;
        }
    }
}
