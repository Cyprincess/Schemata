using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Dispatch;
using Xunit;

namespace Schemata.Transport.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class StreamEndpointExtensionsShould
{
    private const string Upper = "{\"ITEM\":{\"ITEM_VALUE\":\"one\"}}\n{\"COMPLETE\":true}\n";
    private const string Lower = "{\"item\":{\"item_value\":\"one\"}}\n{\"complete\":true}\n";

    [Fact]
    public async Task Keep_The_First_Request_Json_Policy_Independently_For_Each_Mapped_Endpoint() {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpContextAccessor();
        var selections = 0;
        builder.Services.AddScoped<IOptions<JsonSerializerOptions>>(services => {
            Interlocked.Increment(ref selections);
            var request = services.GetRequiredService<IHttpContextAccessor>().HttpContext!.Request;
            return Options.Create(new JsonSerializerOptions {
                PropertyNamingPolicy = request.Query["names"] == "upper" ? JsonNamingPolicy.SnakeCaseUpper : JsonNamingPolicy.SnakeCaseLower,
                WriteIndented = true,
            });
        });
        builder.Services.AddSingleton<IStreamDispatcher, Dispatcher>();
        await using var app = builder.Build();
        app.MapSchemataStream<Request, Item>("/first");
        app.MapSchemataStream<Request, Item>("/second");
        var requests = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapSchemataStream<Request, Item>("/concurrent").AddEndpointFilter(async (invocation, next) => {
            if (Interlocked.Increment(ref requests) == 2) ready.SetResult();
            await ready.Task.WaitAsync(invocation.HttpContext.RequestAborted);
            return await next(invocation);
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await app.StartAsync(deadline.Token);
        using var client = app.GetTestClient();

        var pair = await Task.WhenAll(
            Send(client, "/concurrent?names=upper", deadline.Token),
            Send(client, "/concurrent?names=lower", deadline.Token));
        Assert.Contains(pair[0], new[] { Upper, Lower });
        Assert.Equal(pair[0], pair[1]);
        Assert.Equal(1, Volatile.Read(ref selections));

        Assert.Equal(Upper, await Send(client, "/first?names=upper", deadline.Token));
        Assert.Equal(Upper, await Send(client, "/first?names=lower", deadline.Token));
        Assert.Equal(Lower, await Send(client, "/second?names=lower", deadline.Token));
        Assert.Equal(Lower, await Send(client, "/second?names=upper", deadline.Token));
    }

    [Fact]
    public async Task Use_Schemata_Json_Defaults_When_Stream_Options_Are_Absent() {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IStreamDispatcher, Dispatcher>();
        // The host registers open-generic IOptions<>; shadow only the stream-specific resolution.
        builder.Services.AddSingleton<IOptions<JsonSerializerOptions>>(_ => null!);
        await using var app = builder.Build();
        app.MapSchemataStream<Request, Item>("/default");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await app.StartAsync(deadline.Token);
        using var client = app.GetTestClient();

        Assert.Equal(Lower, await Send(client, "/default", deadline.Token));
    }

    private static async Task<string> Send(HttpClient client, string path, CancellationToken ct) {
        using var body = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(path, body, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsStringAsync(ct);
    }

    private sealed class Request : IStreamRequest<Item>;
    private sealed record Item(string ItemValue);

    private sealed class Dispatcher : IStreamDispatcher
    {
        public async IAsyncEnumerable<TItem> Stream<TRequest, TItem>(TRequest request, ClaimsPrincipal? principal = null,
            [EnumeratorCancellation] CancellationToken ct = default) where TRequest : IStreamRequest<TItem> {
            yield return (TItem)(object)new Item("one");
            await Task.CompletedTask;
        }
    }
}
