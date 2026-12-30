#nullable enable
using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Google.Rpc;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Reflection;
using Grpc.Reflection.V1Alpha;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Core;
using Xunit;

namespace Schemata.Transport.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class EndpointRateLimitShould
{
    private const string Policy = "endpoint-capacity";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_A_Selected_Grpc_Endpoint_With_Native_Quota_Status(bool mixed) {
        using var limiter = new ConcurrencyLimiter(new() { PermitLimit = 1, QueueLimit = 0 });
        using var held = limiter.AttemptAcquire(1);
        await using var app = await StartAsync(limiter, mixed);
        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var client = new HttpClient(handler) { BaseAddress = Address(app) };
        using var channel = GrpcChannel.ForAddress(client.BaseAddress!, new() { HttpClient = client });
        var reflection = new ServerReflection.ServerReflectionClient(channel);

        using var call = reflection.ServerReflectionInfo(deadline: DateTime.UtcNow.AddSeconds(10));
        await call.RequestStream.CompleteAsync();
        var rejected = await Assert.ThrowsAsync<RpcException>(async () => { await call.ResponseStream.MoveNext(default); });
        Assert.Equal(StatusCode.ResourceExhausted, rejected.StatusCode);
        var status = Google.Rpc.Status.Parser.ParseFrom(rejected.Trailers.GetValueBytes("grpc-status-details-bin"));
        Assert.Equal(8, status.Code);
        var info = Assert.Single(status.Details, detail => detail.Is(ErrorInfo.Descriptor)).Unpack<ErrorInfo>();
        Assert.Equal("RESOURCE_EXHAUSTED", info.Reason);
        var quota = Assert.Single(status.Details, detail => detail.Is(QuotaFailure.Descriptor)).Unpack<QuotaFailure>();
        var violation = Assert.Single(quota.Violations);
        Assert.Equal(mixed ? "edge/client:127.0.0.1" : "client:127.0.0.1", violation.Subject);
        Assert.Equal(Policy, violation.QuotaId);

        if (mixed) {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/limited") {
                Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var error = body.RootElement.GetProperty("error");
            Assert.Equal("RESOURCE_EXHAUSTED", error.GetProperty("status").GetString());
            var detail = Assert.Single(error.GetProperty("details").EnumerateArray(),
                value => value.TryGetProperty("violations", out _));
            var httpViolation = Assert.Single(detail.GetProperty("violations").EnumerateArray());
            Assert.Equal(violation.Subject, httpViolation.GetProperty("subject").GetString());
            Assert.Equal(Policy, httpViolation.GetProperty("quota_id").GetString());
        }
    }

    [Fact]
    public async Task Leave_A_Host_Started_Rejection_Unchanged() {
        using var limiter = new ConcurrencyLimiter(new() { PermitLimit = 1, QueueLimit = 0 });
        using var held = limiter.AttemptAcquire(1);
        await using var app = await StartAsync(limiter, mixed: false, startResponse: true);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = Address(app) };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/grpc.reflection.v1alpha.ServerReflection/ServerReflectionInfo") {
            Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent([]),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("host rejection", await response.Content.ReadAsStringAsync());
        Assert.False(response.Headers.Contains("grpc-status"));
        Assert.False(response.TrailingHeaders.Contains("grpc-status"));
    }

    [Fact]
    public async Task Project_Ordered_Repeated_Details_And_Request_Locale_Over_Both_Transports() {
        using var limiter = new ConcurrencyLimiter(new() { PermitLimit = 1, QueueLimit = 0 });
        using var held = limiter.AttemptAcquire(1);
        var violation = new ErrorFieldViolation { Field = "page_token", Reason = SchemataResources.INVALID_PAGE_TOKEN };
        var error = new QuotaExceededException([new() { Subject = "orders", QuotaMetric = "read" }]);
        error.Details!.Add(new QuotaFailureDetail {
            Violations = [new() { Subject = "jobs", QuotaMetric = "write" }],
        });
        error.Details.Add(new BadRequestDetail { FieldViolations = [violation] });
        error.Details.Add(new RetryInfoDetail { RetryDelay = TimeSpan.FromMilliseconds(1500) });
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        try {
            await using var app = await StartAsync(limiter, mixed: true, error: error);
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = Address(app) };
            using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
            var reflection = new ServerReflection.ServerReflectionClient(channel);

            using var call = reflection.ServerReflectionInfo(new Metadata { { "accept-language", "zh-CN" } },
                deadline: DateTime.UtcNow.AddSeconds(10));
            await call.RequestStream.CompleteAsync();
            var rejected = await Assert.ThrowsAsync<RpcException>(async () => { await call.ResponseStream.MoveNext(default); });
            Assert.Equal(StatusCode.ResourceExhausted, rejected.StatusCode);
            var status = Google.Rpc.Status.Parser.ParseFrom(rejected.Trailers.GetValueBytes("grpc-status-details-bin"));
            Assert.Equal(new[] { "orders", "jobs" }, status.Details.Where(detail => detail.Is(QuotaFailure.Descriptor))
                .Select(detail => Assert.Single(detail.Unpack<QuotaFailure>().Violations).Subject));
            var rpcBad = Assert.Single(status.Details, detail => detail.Is(BadRequest.Descriptor)).Unpack<BadRequest>();
            var rpcMessage = Assert.Single(rpcBad.FieldViolations).LocalizedMessage;
            Assert.Equal("zh-CN", rpcMessage.Locale);

            using var request = new HttpRequestMessage(HttpMethod.Get, "/limited") {
                Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.AcceptLanguage.ParseAdd("en-US");
            using var response = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(2), response.Headers.RetryAfter?.Delta);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var details = body.RootElement.GetProperty("error").GetProperty("details").EnumerateArray().ToArray();
            Assert.Equal(new[] { "orders", "jobs" }, details.Where(detail => detail.TryGetProperty("violations", out _))
                .Select(detail => Assert.Single(detail.GetProperty("violations").EnumerateArray()).GetProperty("subject").GetString()));
            var httpBad = Assert.Single(details, detail => detail.TryGetProperty("field_violations", out _));
            var httpMessage = Assert.Single(httpBad.GetProperty("field_violations").EnumerateArray()).GetProperty("localized_message");
            Assert.Equal("en-US", httpMessage.GetProperty("locale").GetString());
            Assert.NotEqual(rpcMessage.Message, httpMessage.GetProperty("message").GetString());
            Assert.Null(violation.LocalizedMessage);
        } finally {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static async Task<WebApplication> StartAsync(ConcurrencyLimiter limiter, bool mixed, bool startResponse = false,
        QuotaExceededException? error = null) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            endpoint => endpoint.Protocols = HttpProtocols.Http2));
        builder.Services.AddSchemataGrpcTransport();
        builder.Services.AddSchemataRateLimiter(options => {
            options.AddPolicy(Policy, _ => RateLimitPartition.Get(Policy, _ => limiter));
            if (error is not null) {
                options.OnRejected = (_, _) => throw error;
            } else if (startResponse) {
                options.OnRejected = async (context, ct) => {
                    context.HttpContext.Response.StatusCode = StatusCodes.Status409Conflict;
                    await context.HttpContext.Response.WriteAsync("host rejection", ct);
                };
            }
        });
        if (mixed) {
            builder.Services.AddSchemataJsonSerializer(_ => { }).AddSchemataJsonTraits();
            builder.Services.AddScoped<IRateLimitSubjectFormatter, EdgeSubject>();
        }

        var app = builder.Build();
        if (mixed) app.UseSchemataExceptionHandler();
        app.UseRouting();
        app.UseRateLimiter();
        app.MapGrpcService<ReflectionServiceImpl>().RequireRateLimiting(Policy);
        if (mixed) app.MapGet("/limited", () => "unexpected dispatch").RequireRateLimiting(Policy);
        await app.StartAsync();
        return app;
    }

    private sealed class EdgeSubject : IRateLimitSubjectFormatter
    {
        public int Order => 0;
        public string Format(HttpContext context, string subject) => $"edge/{subject}";
    }

    private static Uri Address(WebApplication app) => new(app.Services.GetRequiredService<IServer>().Features
        .Get<IServerAddressesFeature>()!.Addresses.Single());
}
