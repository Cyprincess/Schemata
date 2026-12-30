using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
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
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Core;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation.Middlewares;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Xunit;

namespace Schemata.Tenancy.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class TenantRateLimitShould
{
    private const string Policy = "tenant-capacity";
    private const string FirstTenant = "11111111-1111-1111-1111-111111111111";
    private const string SecondTenant = "22222222-2222-2222-2222-222222222222";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Bind_Fallback_Subject_Per_Rejection_And_Preserve_Policy_Metadata(bool metadata, bool anonymous) {
        var current = TenantIdentity.Host;
        using var services = Services(_ => { }, () => current);
        var reject = services.GetRequiredService<IOptions<RateLimiterOptions>>().Value.OnRejected!;
        var lease = new Mock<RateLimitLease>();
        object? supplied = metadata ? "application:shared-quota" : null;
        lease.Setup(value => value.TryGetMetadata(RateLimitMetadata.Subject.Name, out supplied)).Returns(metadata);
        object? retry = TimeSpan.FromSeconds(2);
        lease.Setup(value => value.TryGetMetadata(MetadataName.RetryAfter.Name, out retry)).Returns(true);
        var http = new DefaultHttpContext { RequestServices = services };
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        if (!anonymous) http.User = new(new ClaimsIdentity([new("sub", "users/alice")], "test"));
        var caller = anonymous ? "client:127.0.0.1" : "users/alice";
        foreach (var uid in new Guid?[] {
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"), null,
        }) {
            current = new(uid);
            await using var request = services.CreateAsyncScope();
            http.RequestServices = request.ServiceProvider;
            var error = await Assert.ThrowsAsync<QuotaExceededException>(() => reject(new() { HttpContext = http, Lease = lease.Object }, default).AsTask());
            var subject = Assert.Single(Assert.Single(error.Details!.OfType<QuotaFailureDetail>()).Violations!).Subject;
            Assert.Equal(metadata ? "application:shared-quota" : uid is { } tenant ? $"tenants/{tenant:D}/{caller}" : caller, subject);
            Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(error.Details!.OfType<RetryInfoDetail>()).RetryDelay);
        }
    }

    [Fact]
    public async Task Preserve_The_Subject_Of_An_Application_Quota_Exception_Without_Lease_Metadata() {
        var first = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var failure = new QuotaExceededException([new() { Subject = "users/alice", QuotaId = "application-quota" }]);
        var current = new TenantIdentity(first);
        using var services = Services(options => options.OnRejected = async (_, _) => {
            await Task.Yield();
            throw failure;
        }, () => current);
        var reject = services.GetRequiredService<IOptions<RateLimiterOptions>>().Value.OnRejected!;
        await using var request = services.CreateAsyncScope();
        var http = new DefaultHttpContext { RequestServices = request.ServiceProvider };
        var error = await Assert.ThrowsAsync<QuotaExceededException>(() => reject(new() { HttpContext = http, Lease = Mock.Of<RateLimitLease>() }, default).AsTask());
        Assert.Same(failure, error);
        var violation = Assert.Single(Assert.Single(error.Details!.OfType<QuotaFailureDetail>()).Violations!);
        Assert.Equal("users/alice", violation.Subject);
        Assert.Equal("application-quota", violation.QuotaId);
    }

    [Fact]
    public async Task Preserve_Nonquota_Application_Failure() {
        var failure = new InvalidOperationException("policy-failure");
        using var services = Services(options => options.OnRejected = (_, _) => throw failure);
        var reject = services.GetRequiredService<IOptions<RateLimiterOptions>>().Value.OnRejected!;
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => reject(new() { HttpContext = new DefaultHttpContext(), Lease = Mock.Of<RateLimitLease>() }, default).AsTask()));
    }

    [Fact]
    public async Task Preserve_Explicit_Application_Quota_Error_And_Lease_Subject() {
        var failure = new QuotaExceededException([new() { Subject = "application:quota", QuotaId = "application-limit" }]);
        using var services = Services(options => options.OnRejected = (_, _) => throw failure);
        var lease = new Mock<RateLimitLease>();
        object? supplied = "application:quota";
        lease.Setup(value => value.TryGetMetadata(RateLimitMetadata.Subject.Name, out supplied)).Returns(true);
        var reject = services.GetRequiredService<IOptions<RateLimiterOptions>>().Value.OnRejected!;
        var error = await Assert.ThrowsAsync<QuotaExceededException>(() => reject(new() { HttpContext = new DefaultHttpContext(), Lease = lease.Object }, default).AsTask());
        Assert.Same(failure, error);
        var violation = Assert.Single(Assert.Single(error.Details!.OfType<QuotaFailureDetail>()).Violations!);
        Assert.Equal("application:quota", violation.Subject);
        Assert.Equal("application-limit", violation.QuotaId);
    }

    [Fact]
    public async Task Preserve_Started_Application_Response_With_Installed_Tenancy() {
        var http = new DefaultHttpContext();
        var response = new Mock<IHttpResponseFeature>();
        response.SetupGet(value => value.HasStarted).Returns(true);
        http.Features.Set(response.Object);
        var called = false;
        using var services = Services(options => options.OnRejected = (_, _) => {
            called = true;
            return ValueTask.CompletedTask;
        });
        await services.GetRequiredService<IOptions<RateLimiterOptions>>().Value.OnRejected!(
            new() { HttpContext = http, Lease = Mock.Of<RateLimitLease>() }, default);
        Assert.True(called);
        response.VerifySet(value => value.StatusCode = It.IsAny<int>(), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shared_Application_Partition_Rejects_Second_Tenant_With_Current_Diagnostic(bool tenancy) {
        await using var app = await StartAsync(options =>
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                RateLimitPartition.GetFixedWindowLimiter("application-shared", _ => new() {
                    PermitLimit = 1, Window = TimeSpan.FromHours(1), QueueLimit = 0,
                })), policy: null, tenancy: tenancy);
        using var client = CreateClient(app);
        using var first = await GetAsync(client, FirstTenant);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var rejected = await GetAsync(client, SecondTenant);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        using var body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        var error = body.RootElement.GetProperty("error");
        Assert.Equal("RESOURCE_EXHAUSTED", error.GetProperty("status").GetString());
        var quota = Assert.Single(error.GetProperty("details").EnumerateArray(), detail => detail.TryGetProperty("violations", out _));
        var subject = Assert.Single(quota.GetProperty("violations").EnumerateArray()).GetProperty("subject").GetString();
        Assert.Equal(tenancy ? $"tenants/{SecondTenant}/users/alice" : "users/alice", subject);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Project_Current_Tenant_And_Lease_Metadata_Over_Http_And_Grpc(bool grpcFirst) {
        const string explicitSubject = "application:approved/subject:42";
        using var fallbackLease = new RejectedLease(null);
        using var explicitLease = new RejectedLease(explicitSubject);
        await using var app = await StartAsync(options => options.AddPolicy(Policy, context => {
            var supplied = context.Request.Headers.ContainsKey("x-use-lease-subject");
            return RateLimitPartition.Get(supplied, key => new RejectingLimiter(key ? explicitLease : fallbackLease));
        }), Policy, grpcFirst: grpcFirst);
        using var http = CreateClient(app);
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var reflection = new ServerReflection.ServerReflectionClient(channel);

        var first = await AssertRejectedAsync(http, reflection, FirstTenant);
        var second = await AssertRejectedAsync(http, reflection, SecondTenant);
        Assert.Equal($"tenants/{FirstTenant}/users/alice", first);
        Assert.Equal($"tenants/{SecondTenant}/users/alice", second);
        Assert.NotEqual(first, second);
        Assert.Equal(explicitSubject, await AssertRejectedAsync(http, reflection, SecondTenant, supplied: true));
    }

    private static async Task<string> AssertRejectedAsync(HttpClient http, ServerReflection.ServerReflectionClient reflection,
        string tenant, bool supplied = false) {
        var headers = new Metadata { { "x-tenant-id", tenant } };
        if (supplied) headers.Add("x-use-lease-subject", "yes");
        using var call = reflection.ServerReflectionInfo(headers, deadline: DateTime.UtcNow.AddSeconds(10));
        await call.RequestStream.CompleteAsync();
        var rejected = await Assert.ThrowsAsync<RpcException>(async () => { await call.ResponseStream.MoveNext(default); });
        Assert.Equal(StatusCode.ResourceExhausted, rejected.StatusCode);
        var status = Google.Rpc.Status.Parser.ParseFrom(rejected.Trailers.GetValueBytes("grpc-status-details-bin"));
        Assert.Equal(8, status.Code);
        var quota = Assert.Single(status.Details, detail => detail.Is(QuotaFailure.Descriptor)).Unpack<QuotaFailure>();
        var violation = Assert.Single(quota.Violations);
        Assert.Equal(Policy, violation.QuotaId);
        var retry = Assert.Single(status.Details, detail => detail.Is(RetryInfo.Descriptor)).Unpack<RetryInfo>();
        Assert.Equal(TimeSpan.FromMilliseconds(1500), retry.RetryDelay.ToTimeSpan());

        using var response = await GetAsync(http, tenant, supplied);
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(2), response.Headers.RetryAfter?.Delta);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = body.RootElement.GetProperty("error");
        Assert.Equal("RESOURCE_EXHAUSTED", error.GetProperty("status").GetString());
        var details = error.GetProperty("details");
        var httpQuota = Assert.Single(details.EnumerateArray(), detail => detail.TryGetProperty("violations", out _));
        var httpViolation = Assert.Single(httpQuota.GetProperty("violations").EnumerateArray());
        Assert.Equal(violation.Subject, httpViolation.GetProperty("subject").GetString());
        Assert.Equal(Policy, httpViolation.GetProperty("quota_id").GetString());
        var httpRetry = Assert.Single(details.EnumerateArray(), detail => detail.TryGetProperty("retry_delay", out _));
        Assert.Equal("00:00:01.5000000", httpRetry.GetProperty("retry_delay").GetString());
        return violation.Subject;
    }

    private static async Task<WebApplication> StartAsync(Action<RateLimiterOptions> configure, string? policy, bool tenancy = true, bool grpcFirst = true) {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            endpoint => endpoint.Protocols = HttpProtocols.Http2));
        builder.Services.AddSchemataJsonSerializer(_ => { }).AddSchemataJsonTraits();
        if (grpcFirst) builder.Services.AddSchemataGrpcTransport();
        if (tenancy) {
            var catalog = new Mock<ITenantManager<SchemataTenant>>();
            foreach (var uid in new[] { Guid.Parse(FirstTenant), Guid.Parse(SecondTenant) }) {
                catalog.Setup(manager => manager.FindByTenantId(uid, It.IsAny<CancellationToken>()))
                       .ReturnsAsync(new SchemataTenant { Uid = uid, Timestamp = uid });
            }

            builder.Services.AddSingleton(catalog.Object);
            new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
                .ConfigureServices(builder.Services, new(), new(), builder.Configuration, builder.Environment);
            new SchemataTenancyBuilder<SchemataTenant>(builder.Services).UseHeaderResolver();
        }
        if (!grpcFirst) builder.Services.AddSchemataGrpcTransport();
        builder.Services.AddSchemataRateLimiter(configure);

        var app = builder.Build();
        app.UseSchemataExceptionHandler();
        app.UseRouting();
        if (tenancy) app.UseMiddleware<SchemataTenancyMiddleware<SchemataTenant>>();
        app.Use((context, next) => {
            context.User = new(new ClaimsIdentity([new("sub", "users/alice")], "test"));
            return next(context);
        });
        app.UseRateLimiter();
        var endpoint = app.MapGet("/limited", () => "accepted");
        if (policy is not null) {
            endpoint.RequireRateLimiting(policy);
            app.MapGrpcService<ReflectionServiceImpl>().RequireRateLimiting(policy);
        }
        await app.StartAsync();
        return app;
    }

    private static HttpClient CreateClient(WebApplication app) =>
        new(new SocketsHttpHandler { UseProxy = false }) {
            BaseAddress = new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()),
        };

    private static async Task<HttpResponseMessage> GetAsync(HttpClient http, string tenant, bool supplied = false) {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/limited") {
            Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.Add("x-tenant-id", tenant);
        if (supplied) request.Headers.Add("x-use-lease-subject", "yes");
        return await http.SendAsync(request);
    }

    private sealed class RejectingLimiter(RateLimitLease lease) : RateLimiter
    {
        public override TimeSpan? IdleDuration => null;
        public override RateLimiterStatistics? GetStatistics() => null;
        protected override RateLimitLease AttemptAcquireCore(int permitCount) => lease;
        protected override ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken) => new(lease);
    }

    private sealed class RejectedLease(string? subject) : RateLimitLease
    {
        public override bool IsAcquired => false;
        public override IEnumerable<string> MetadataNames => subject is null
            ? [MetadataName.RetryAfter.Name] : [MetadataName.RetryAfter.Name, RateLimitMetadata.Subject.Name];

        public override bool TryGetMetadata(string metadataName, out object? metadata) {
            if (metadataName == MetadataName.RetryAfter.Name) {
                metadata = TimeSpan.FromMilliseconds(1500);
                return true;
            }

            metadata = metadataName == RateLimitMetadata.Subject.Name ? subject : null;
            return metadata is not null;
        }
    }

    private static ServiceProvider Services(Action<RateLimiterOptions> configure, Func<TenantIdentity>? identity = null) {
        var services = new ServiceCollection().AddLogging().AddSchemataRateLimiter(configure);
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        if (identity is not null) services.AddScoped(typeof(TenantIdentity), _ => identity());
        return services.BuildServiceProvider();
    }
}
