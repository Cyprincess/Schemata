using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation.Middlewares;
using Schemata.Tenancy.Foundation.Resolvers;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Xunit;

namespace Schemata.Tenancy.Integration.Tests;

[Trait("Layer", "Integration")]
public class TenantHttpShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_Scheme_Binds_Principal_Tenant_And_Rejects_Request_Conflict(bool mvcFilter) {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var observations = new Observations();
        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => {
            services.AddRouting();
            services.AddHttpContextAccessor();
            services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, TenantAuthentication>("tenant", null);
            services.AddAuthorization();
            services.AddControllers(options => {
                if (mvcFilter) options.Filters.Add(new AuthorizeFilter(new AuthorizationPolicyBuilder("tenant").RequireAuthenticatedUser().Build()));
            }).AddApplicationPart(typeof(TenantProbeController).Assembly);
            services.AddSingleton(observations);
            services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(connection).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
            services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
            services.AddScoped<ITenantResolver, RequestHeaderResolver>();
            services.AddScoped<ITenantResolver, RequestPrincipalResolver>();
            new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
                .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
            services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, tenant, _) => tenant.AddScoped<TenantProbe>()));
        }).Configure(app => {
            app.UseRouting();
            app.UseSchemataExceptionHandler();
            app.UseMiddleware<SchemataTenancyMiddleware<SchemataTenant>>();
            app.UseAuthentication();
            app.UseMiddleware<SchemataTenantPrincipalMiddleware<SchemataTenant>>();
            app.UseAuthorization();
            app.UseEndpoints(endpoints => {
                if (mvcFilter) endpoints.MapControllers();
                else endpoints.MapGet("/probe", async context => {
                    var probe = context.RequestServices.GetRequiredService<TenantProbe>();
                    var identity = context.RequestServices.GetRequiredService<TenantIdentity>();
                    await context.Response.WriteAsync($"{probe.Uid:D}|{identity.Uid:D}");
                }).RequireAuthorization(new AuthorizationPolicyBuilder("tenant").RequireAuthenticatedUser().Build());
            });
        })).StartAsync();
        var a = new SchemataTenant { Name = "a" };
        var b = new SchemataTenant { Name = "b" };
        await using (var scope = host.Services.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<TenantStorageShould.Database>().Database.EnsureCreatedAsync();
            var manager = scope.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            await manager.CreateAsync(a, default);
            await manager.CreateAsync(b, default);
        }
        using var client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/probe");
        request.Headers.Add("x-auth-tenant", a.Uid.ToString());
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"{a.Uid:D}|{a.Uid:D}", await response.Content.ReadAsStringAsync());
        if (mvcFilter) Assert.Equal(a.Uid, observations.DisposedUnder);
        using var conflict = new HttpRequestMessage(HttpMethod.Get, "/probe");
        conflict.Headers.Add("x-tenant-id", a.Uid.ToString());
        conflict.Headers.Add("x-auth-tenant", b.Uid.ToString());
        using var rejected = await client.SendAsync(conflict);
        Assert.NotEqual(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Contains("error", await rejected.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        await host.StopAsync();
    }

    [Fact]
    public async Task Scoped_Initializer_Selects_And_Rebinds_Real_Requests_Without_Leaking_The_Owner() {
        var a = new SchemataTenant { Uid = Guid.NewGuid() };
        var b = new SchemataTenant { Uid = Guid.NewGuid() };
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(value => value.FindByTenantId(a.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(a);
        manager.Setup(value => value.FindByTenantId(b.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(b);
        var restored = new ConcurrentDictionary<string, TaskCompletionSource<bool>>();
        var disposed = new ConcurrentDictionary<string, TaskCompletionSource>();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var endpoints = 0;
        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => {
            services.AddRouting();
            services.AddHttpContextAccessor();
            services.AddAuthentication("tenant").AddScheme<AuthenticationSchemeOptions, TenantAuthentication>("tenant", null);
            services.AddSingleton(manager.Object);
            services.AddScoped<ITenantContextInitializer<SchemataTenant>, HeaderInitializer>();
            services.AddScoped<RequestCleanup>();
            new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
                .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
            services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, tenant, _) =>
                tenant.AddScoped<RequestCleanup>()));
        }).Configure(app => {
            app.UseRouting();
            app.UseSchemataExceptionHandler();
            app.Use(async (HttpContext http, RequestDelegate next) => {
                var original = http.RequestServices;
                try { await next(http); }
                finally { restored[http.Request.Path.Value!].SetResult(ReferenceEquals(original, http.RequestServices)); }
            });
            app.UseMiddleware<SchemataTenancyMiddleware<SchemataTenant>>();
            app.UseAuthentication();
            app.UseMiddleware<SchemataTenantPrincipalMiddleware<SchemataTenant>>();
            app.UseEndpoints(routes => routes.MapGet("/{probe}", async http => {
                var cleanup = http.RequestServices.GetRequiredService<RequestCleanup>();
                var done = disposed.GetOrAdd(http.Request.Path.Value!, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
                cleanup.Disposed = done.SetResult;
                var uid = http.RequestServices.GetRequiredService<TenantIdentity>().Uid;
                if (http.Request.Path == "/parallel-a" || http.Request.Path == "/parallel-b") {
                    if (Interlocked.Increment(ref endpoints) == 2) arrived.TrySetResult();
                    await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                await http.Response.WriteAsync(uid?.ToString() ?? "host");
            }));
        })).StartAsync();
        using var client = host.GetTestClient();

        await CheckAsync("/none", null, null, "host");
        await CheckAsync("/request", a, null, a.Uid.ToString());
        await CheckAsync("/principal", null, b, b.Uid.ToString());
        await CheckAsync("/agreement", a, a, a.Uid.ToString());
        await CheckAsync("/conflict", a, b, null);
        await Task.WhenAll(CheckAsync("/parallel-a", a, null, a.Uid.ToString()), CheckAsync("/parallel-b", null, b, b.Uid.ToString()));

        Assert.Equal(7, restored.Count);
        Assert.Equal(6, disposed.Count);
        Assert.DoesNotContain("/conflict", disposed.Keys);

        async Task CheckAsync(string path, SchemataTenant? requestTenant, SchemataTenant? principalTenant, string? expected) {
            var returned = restored.GetOrAdd(path, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (requestTenant is not null) request.Headers.Add("x-custom-tenant", requestTenant.Uid.ToString());
            if (principalTenant is not null) request.Headers.Add("x-auth-tenant", principalTenant.Uid.ToString());
            using var response = await client.SendAsync(request);
            if (expected is null) {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            } else {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(expected, await response.Content.ReadAsStringAsync());
                await disposed[path].Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            Assert.True(await returned.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }

    private sealed class HeaderInitializer(IHttpContextAccessor http, ITenantManager<SchemataTenant> manager, IServiceProvider services)
        : ITenantContextInitializer<SchemataTenant>
    {
        public SchemataTenant? Tenant { get; private set; }

        public async Task InitializeAsync(TenantResolutionStage stage, CancellationToken ct) {
            var request = http.HttpContext!;
            var value = stage == TenantResolutionStage.Request ? request.Request.Headers["x-custom-tenant"].ToString()
                : request.User.FindFirst("Tenant")?.Value;
            if (Guid.TryParse(value, out var id)) Tenant = await manager.FindByTenantId(id, ct);
        }

        public Task InitializeAsync(SchemataTenant tenant, CancellationToken ct) {
            Tenant = tenant;
            return Task.CompletedTask;
        }

        public Task<IServiceProvider> GetBaseServiceProviderAsync(CancellationToken ct) => Task.FromResult(services);
    }

    private sealed class RequestCleanup : IAsyncDisposable
    {
        public Action? Disposed { get; set; }

        public ValueTask DisposeAsync() {
            Disposed?.Invoke();
            return ValueTask.CompletedTask;
        }
    }

    public sealed class TenantProbe(SchemataTenant tenant) { public Guid Uid => tenant.Uid; }
    public sealed class Observations { public Guid? DisposedUnder; }

    public sealed class TenantAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (!Request.Headers.TryGetValue("x-auth-tenant", out var uid)) return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim("Tenant", uid.ToString())], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}

[Route("/probe")]
public sealed class TenantProbeController(TenantHttpShould.Observations observations, TenantIdentity identity) : ControllerBase, IDisposable
{
    [HttpGet]
    public string Get([FromServices] TenantHttpShould.TenantProbe probe) => $"{probe.Uid:D}|{identity.Uid:D}";
    public void Dispose() => observations.DisposedUnder = identity.Uid;
}
