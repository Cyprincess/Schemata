using System;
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
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation.Middlewares;
using Schemata.Tenancy.Foundation.Resolvers;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Xunit;

namespace Schemata.Tenancy.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class TenantCompositionShould
{
    [Fact]
    public async Task Compose_The_Tenant_Evaluator_When_Authorization_Is_Registered_First() {
        var tenant  = new SchemataTenant { Uid = Guid.NewGuid(), Timestamp = Guid.NewGuid() };
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(value => value.FindByTenantId(tenant.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);

        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices(services => {
            services.AddRouting();
            services.AddHttpContextAccessor();
            services.AddSingleton(manager.Object);
            services.AddAuthentication("tenant").AddScheme<AuthenticationSchemeOptions, PrincipalScheme>("tenant", null);
            services.AddAuthorization();
            services.AddScoped<ITenantResolver, RequestPrincipalResolver>();
            var feature = new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>();
            var configuration = new ConfigurationBuilder().Build();
            feature.ConfigureServices(services, new(), new(), configuration, null!);
            feature.FinalizeServices(services, new(), new(), configuration, null!);
        }).Configure(app => {
            app.UseRouting();
            app.UseMiddleware<SchemataTenancyMiddleware<SchemataTenant>>();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseEndpoints(endpoints => {
                endpoints.MapGet("/probe", async context => {
                    var resolved = context.RequestServices.GetRequiredService<SchemataTenant>();
                    var identity = context.RequestServices.GetRequiredService<TenantIdentity>();
                    await context.Response.WriteAsync($"{resolved.Uid:D}|{identity.Uid:D}");
                }).RequireAuthorization(new AuthorizationPolicyBuilder("tenant").RequireAuthenticatedUser().Build());
            });
        })).StartAsync();

        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("x-tenant-claim", tenant.Uid.ToString("D"));
        using var response = await client.GetAsync("/probe");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"{tenant.Uid:D}|{tenant.Uid:D}", await response.Content.ReadAsStringAsync());
        await host.StopAsync();
    }

    [Fact]
    public async Task Schemata_Tenancy_And_Authentication_Bind_Principal_Before_Authorization() {
        var tenant  = new SchemataTenant { Uid = Guid.NewGuid(), Timestamp = Guid.NewGuid() };
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(value => value.FindByTenantId(tenant.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);

        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer().ConfigureServices((context, services) => {
            services.AddHttpContextAccessor();
            services.AddSingleton(manager.Object);
            services.AddScoped<ITenantResolver, RequestPrincipalResolver>();
            services.AddSchemata(context.Configuration, context.HostingEnvironment, schema => {
                schema.UseRouting();
                schema.UseAuthentication(
                    auth => auth.AddScheme<AuthenticationSchemeOptions, PrincipalScheme>("tenant", null),
                    options => options.DefaultAuthenticateScheme = "tenant",
                    null);
                schema.UseTenancy();
            });
        }).Configure((context, app) => {
            app.UseSchemata(context.Configuration, context.HostingEnvironment);
            app.UseEndpoints(endpoints => {
                RequestDelegate probe = async context => {
                    var resolved = context.RequestServices.GetRequiredService<SchemataTenant>();
                    var identity = context.RequestServices.GetRequiredService<TenantIdentity>();
                    await context.Response.WriteAsync($"{resolved.Uid:D}|{identity.Uid:D}");
                };
                endpoints.MapGet("/default", probe);
                endpoints.MapGet("/probe", probe).RequireAuthorization(new AuthorizationPolicyBuilder("tenant").RequireAuthenticatedUser().Build());
            });
        })).StartAsync();

        using var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("x-tenant-claim", tenant.Uid.ToString("D"));
        using var unprotected = await client.GetAsync("/default");
        Assert.Equal(HttpStatusCode.OK, unprotected.StatusCode);
        Assert.Equal($"{tenant.Uid:D}|{tenant.Uid:D}", await unprotected.Content.ReadAsStringAsync());

        using var response = await client.GetAsync("/probe");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"{tenant.Uid:D}|{tenant.Uid:D}", await response.Content.ReadAsStringAsync());
        await host.StopAsync();
    }

    private sealed class PrincipalScheme(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (!Request.Headers.TryGetValue("x-tenant-claim", out var uid)) {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim("Tenant", uid.ToString())], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
