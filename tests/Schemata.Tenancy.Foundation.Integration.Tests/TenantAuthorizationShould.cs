using System;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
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
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Entity.Repository;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Xunit;

namespace Schemata.Tenancy.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class TenantAuthorizationShould
{
    private const string Scheme = "tenant";
    private static readonly Guid TenantUid = new("3bb3e9d0-1c94-4eef-88d0-11012fc5481a");

    [Fact]
    public async Task Resolve_A_Tenant_Without_Authorization_Services() {
        using var host = await StartHostAsync(schema => schema.UseTenancy().UseHeaderResolver(),
            app => app.UseEndpoints(endpoints => endpoints.MapGet("/tenant", DescribeTenant)));
        using var client = host.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        request.Headers.Add("x-tenant-id", TenantUid.ToString("D"));
        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"{TenantUid:D}|{TenantUid:D}", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Evaluate_Endpoint_Policy_After_Binding_The_Explicit_Scheme_Principal(bool tenancyFirst) {
        using var host = await StartHostAsync(schema => {
            if (tenancyFirst) RegisterTenancy(schema);
            schema.UseAuthentication(RegisterSchemes, options => options.DefaultScheme = "bootstrap", null);
            if (!tenancyFirst) RegisterTenancy(schema);
        }, MapProtectedEndpoint);
        using var client = host.GetTestClient();

        await AssertAccessAsync(client, "alice", "bob");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Compose_With_Native_Authorization_In_Either_Service_Hook_Order(bool tenancyFirst) {
        using var host = await StartHostAsync(schema => {
            RegisterTenancy(schema);
            RegisterNative(schema, TenancyOrder + (tenancyFirst ? 1 : -1));
        }, MapProtectedEndpoint);
        using var client = host.GetTestClient();

        await AssertAccessAsync(client, "alice", "bob");
    }

    [Fact]
    public async Task Bind_The_Policy_Principal_When_A_Later_Finalizer_Adds_Authorization() {
        using var host = await StartHostAsync(schema => {
            RegisterTenancy(schema);
            RegisterNative(schema, TenancyOrder + 1, addAuthorization: false);
            schema.Options.AddFeature(typeof(LateAuthorization), new LateAuthorization());
        }, MapProtectedEndpoint);
        using var client = host.GetTestClient();

        await AssertAccessAsync(client, "alice", "bob");
    }

    [Fact]
    public async Task Bind_The_Policy_Principal_When_Authorization_Is_Added_After_AddSchemata() {
        using var host = await StartHostAsync(schema => {
            RegisterTenancy(schema);
            RegisterNative(schema, TenancyOrder + 1, addAuthorization: false);
        }, MapProtectedEndpoint, services => services.AddAuthorization());
        using var client = host.GetTestClient();

        await AssertAccessAsync(client, "alice", "bob");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Keep_The_Host_Evaluator_Override_When_Authorizing_A_Tenant_Principal(bool keyed) {
        using var host = await StartHostAsync(schema => {
            if (keyed) RegisterNative(schema, TenancyOrder + 1, addAuthorization: false);
            else schema.UseAuthentication(RegisterSchemes, options => options.DefaultScheme = "bootstrap", null);
            RegisterTenancy(schema);
            schema.ConfigureServices(services => {
                if (keyed) {
                    services.AddScoped(_ => new AccessRule("bob", TenantUid));
                    services.AddKeyedScoped<IPolicyEvaluator, SubjectPolicyEvaluator>("Schemata.Tenancy.PolicyEvaluator");
                } else {
                    RegisterOverride(services, TenantUid);
                }
            });
        }, MapProtectedEndpoint, keyed ? services => services.AddAuthorization() : null);
        using var client = host.GetTestClient();

        await AssertAccessAsync(client, "bob", "alice");
    }

    [Fact]
    public async Task Let_An_Explicit_Later_Unkeyed_Registration_Own_Policy_Evaluation() {
        using var host = await StartHostAsync(schema => {
            schema.UseAuthentication(RegisterSchemes, options => options.DefaultScheme = "bootstrap", null);
            RegisterTenancy(schema);
        }, MapProtectedEndpoint, services => RegisterOverride(services, null));
        using var client = host.GetTestClient();

        await AssertAccessAsync(client, "bob", "alice", "host");
    }

    private static void RegisterOverride(IServiceCollection services, Guid? scope) {
        services.AddScoped(_ => new AccessRule("bob", scope));
        services.AddScoped<IPolicyEvaluator>(sp => new SubjectPolicyEvaluator(
            sp.GetRequiredService<IAuthorizationService>(), sp.GetRequiredService<AccessRule>()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolve_The_Keyed_Evaluator_From_The_Tenant_Selected_By_Authentication(bool late) {
        using var host = await StartHostAsync(schema => {
            if (late) RegisterNative(schema, TenancyOrder + 1, addAuthorization: false);
            else schema.UseAuthentication(RegisterSchemes, options => options.DefaultScheme = "bootstrap", null);
            RegisterTenancy(schema).ForTenant(TenantUid.ToString("D"), services => {
                services.AddScoped(_ => new AccessRule("bob", TenantUid));
                services.AddKeyedScoped<IPolicyEvaluator, SubjectPolicyEvaluator>("Schemata.Tenancy.PolicyEvaluator");
                services.AddAuthorization();
            });
        }, MapProtectedEndpoint, late ? services => services.AddAuthorization() : null);
        using var client = host.GetTestClient();

        await AssertAccessAsync(client, "bob", "alice");
    }

    private static Task<IHost> StartHostAsync(Action<SchemataBuilder> configure, Action<IApplicationBuilder> pipeline,
        Action<IServiceCollection>? afterSchemata = null) {
        var tenant = new SchemataTenant { Uid = TenantUid, Timestamp = TenantUid };
        var catalog = new Mock<ITenantManager<SchemataTenant>>();
        catalog.Setup(manager => manager.FindByTenantId(TenantUid, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);

        return new HostBuilder()
            .UseDefaultServiceProvider(options => {
                options.ValidateOnBuild = true;
                options.ValidateScopes = true;
            })
            .ConfigureWebHost(web => web.UseTestServer().ConfigureServices((context, services) => {
                services.AddHttpContextAccessor();
                services.AddSingleton(catalog.Object);
                services.AddSingleton(new Mock<IRepository<SchemataTenant>>(MockBehavior.Strict).Object);
                services.AddSingleton(new Mock<IRepository<SchemataTenantHost>>(MockBehavior.Strict).Object);
                services.AddSingleton(new Mock<IResourceMutation<SchemataTenant>>(MockBehavior.Strict).Object);
                services.AddSingleton(new Mock<IResourceMutation<SchemataTenantHost>>(MockBehavior.Strict).Object);
                services.AddSchemata(context.Configuration, context.HostingEnvironment, schema => {
                    schema.UseRouting();
                    configure(schema);
                });
                afterSchemata?.Invoke(services);
            }).Configure(pipeline)).StartAsync();
    }

    private static SchemataTenancyBuilder<SchemataTenant> RegisterTenancy(SchemataBuilder schema) =>
        schema.UseTenancy().UsePrincipalResolver().ForTenant(TenantUid.ToString("D"),
            services => services.AddScoped(_ => new TenantAccess("alice")));

    private static void RegisterSchemes(AuthenticationBuilder auth) {
        auth.AddScheme<AuthenticationSchemeOptions, PrincipalScheme>("bootstrap", null);
        auth.AddScheme<AuthenticationSchemeOptions, PrincipalScheme>(Scheme, null);
    }

    private static void MapProtectedEndpoint(IApplicationBuilder app) {
        var policy = new AuthorizationPolicyBuilder(Scheme).RequireAuthenticatedUser()
            .RequireAssertion(context => context.Resource is HttpContext http
                && http.RequestServices.GetService<TenantAccess>()?.Subject == context.User.Identity?.Name)
            .Build();
        app.UseEndpoints(endpoints => endpoints.MapGet("/tenant", DescribeTenant).RequireAuthorization(policy));
    }

    private static string DescribeTenant(HttpContext context) {
        var identity = context.RequestServices.GetRequiredService<TenantIdentity>();
        return identity.Uid is { } uid ? $"{context.RequestServices.GetRequiredService<SchemataTenant>().Uid:D}|{uid:D}" : "host";
    }

    private static async Task AssertAccessAsync(HttpClient client, string allowed, string denied, string? expectedScope = null) {
        using var admitted = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        admitted.Headers.Add("X-User", allowed);
        using var accepted = await client.SendAsync(admitted);
        using var rejected = new HttpRequestMessage(HttpMethod.Get, "/tenant");
        rejected.Headers.Add("X-User", denied);
        using var forbidden = await client.SendAsync(rejected);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(expectedScope ?? $"{TenantUid:D}|{TenantUid:D}", await accepted.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    private const int TenancyOrder = SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>,
        SchemataTenant, SchemataTenantHost>.DefaultOrder;

    private static void RegisterNative(SchemataBuilder schema, int order, bool addAuthorization = true) =>
        schema.Options.AddFeature(typeof(NativeAuthorization), new NativeAuthorization(order, addAuthorization));

    private sealed class LateAuthorization : FeatureBase, IFeatureFinalizer
    {
        public override int Order => TenancyOrder + 2;

        public void FinalizeServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators,
            IConfiguration configuration, IWebHostEnvironment environment) => services.AddAuthorization();
    }

    private sealed class NativeAuthorization(int order, bool addAuthorization) : FeatureBase
    {
        public override int Order => order;
        public override int Priority => SchemataAuthenticationFeature.DefaultPriority + 200_000;

        public override void ConfigureServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators,
            IConfiguration configuration, IWebHostEnvironment environment) {
            RegisterSchemes(services.AddAuthentication("bootstrap"));
            if (addAuthorization) services.AddAuthorization();
        }

        public override void ConfigureApplication(IApplicationBuilder app, IConfiguration configuration, IWebHostEnvironment environment) {
            app.UseAuthentication();
            app.UseAuthorization();
        }
    }

    private sealed class PrincipalScheme(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (Scheme.Name != TenantAuthorizationShould.Scheme || !Request.Headers.TryGetValue("X-User", out var user)) {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim("Tenant", TenantUid.ToString("D")), new Claim(ClaimTypes.Name, user.ToString())], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class SubjectPolicyEvaluator(IAuthorizationService authorization, AccessRule access) : PolicyEvaluator(authorization)
    {
        public override Task<PolicyAuthorizationResult> AuthorizeAsync(AuthorizationPolicy policy, AuthenticateResult authenticationResult,
            HttpContext context, object? resource) {
            var result = context.RequestServices.GetRequiredService<TenantIdentity>().Uid == access.Scope
                      && context.User.Identity?.Name == access.Subject
                ? PolicyAuthorizationResult.Success()
                : PolicyAuthorizationResult.Forbid();
            return Task.FromResult(result);
        }
    }

    private sealed record TenantAccess(string Subject);
    private sealed record AccessRule(string Subject, Guid? Scope);
}
