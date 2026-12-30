using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Schemata.Core.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class AuthenticationFeatureShould
{
    [Fact]
    public async Task UseAuthentication_Authenticates_And_Enforces_Endpoint_Policy() {
        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices((context, services) => services.AddSchemata(context.Configuration, context.HostingEnvironment, schema => {
                schema.UseRouting();
                schema.UseAuthentication(auth => auth.AddScheme<AuthenticationSchemeOptions, ReaderScheme>("reader", null),
                    options => options.DefaultScheme = "reader", null);
            }))
            .Configure(app => app.UseEndpoints(endpoints => endpoints.MapGet("/reading-room",
                (HttpContext context) => context.User.Identity?.Name ?? string.Empty)
                .RequireAuthorization(new AuthorizationPolicyBuilder().RequireAuthenticatedUser()
                    .RequireClaim(ClaimTypes.Name, "reader").Build())))).StartAsync();
        using var client = host.GetTestClient();
        using var anonymous = await client.GetAsync("/reading-room");
        using var rejected = new HttpRequestMessage(HttpMethod.Get, "/reading-room");
        rejected.Headers.Add("X-User", "visitor");
        using var forbidden = await client.SendAsync(rejected);
        using var accepted = new HttpRequestMessage(HttpMethod.Get, "/reading-room");
        accepted.Headers.Add("X-User", "reader");
        using var allowed = await client.SendAsync(accepted);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal("reader", await allowed.Content.ReadAsStringAsync());
    }

    private sealed class ReaderScheme(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (!Request.Headers.TryGetValue("X-User", out var user)) {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, user.ToString())], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new(principal, Scheme.Name)));
        }
    }
}
