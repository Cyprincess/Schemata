using System;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Session;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Net.Http.Headers;
using Moq;
using Schemata.Core;
using Schemata.Core.Features;
using Xunit;

namespace Schemata.Core.Tests;

[Trait("Layer", "Integration")]
public sealed class StatePipelineShould
{
    [Fact]
    public async Task Commit_Session_After_Endpoint_Through_The_Default_Global_Branch() {
        using var host = await NewSchemataHostAsync(
            builder => builder.UseSession<DistributedSessionStore>(),
            null,
            endpoints => {
                endpoints.MapGet("/session/increment", async context => {
                    context.Session.SetString("count", "1");
                    await context.Response.WriteAsync("incremented");
                });
                endpoints.MapGet("/session/read", async context => {
                    await context.Response.WriteAsync(context.Session.GetString("count") ?? string.Empty);
                });
            });

        using var client = NewCookieClient(host);

        using (var response = await client.GetAsync("/session/increment")) {
            response.EnsureSuccessStatusCode();
            Assert.Equal("incremented", await response.Content.ReadAsStringAsync());
            Assert.True(response.Headers.Contains("Set-Cookie"), "the session commit should establish the session cookie");
        }

        using var next = await client.GetAsync("/session/read");
        next.EnsureSuccessStatusCode();
        Assert.Equal("1", await next.Content.ReadAsStringAsync());
        await host.StopAsync();
    }

    [Fact]
    public async Task Clear_Session_Feature_On_The_Exception_Path() {
        var configuration = new ConfigurationBuilder().Build();
        var installed     = false;
        var cleared       = false;

        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices(services => {
                services.AddDistributedMemoryCache();
                services.AddRouting();
                var builder = new SchemataBuilder(configuration, null!);
                builder.UseSession<DistributedSessionStore>();
                builder.Invoke(services);
            })
            .Configure(app => {
                app.Use(async (HttpContext context, Func<Task> next) => {
                    try {
                        await next();
                    }
                    catch (InvalidOperationException error) when (error.Message == "endpoint-failure") {
                        cleared = context.Features.Get<ISessionFeature>() is null;
                        context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                        await context.Response.WriteAsync("failed");
                    }
                });
                new SchemataSessionFeature<DistributedSessionStore>().ConfigureApplication(app, configuration, null!);
                app.UseRouting();
                app.UseEndpoints(endpoints => endpoints.MapGet("/session/throw", context => {
                    installed = context.Features.Get<ISessionFeature>() is not null;
                    context.Session.SetString("count", "1");
                    throw new InvalidOperationException("endpoint-failure");
                }));
            })).StartAsync();

        using var client   = host.GetTestClient();
        using var response = await client.GetAsync("/session/throw");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("failed", await response.Content.ReadAsStringAsync());
        Assert.True(installed, "the session feature should be installed while the endpoint runs");
        Assert.True(cleared, "the session feature should be cleared when the exception crosses the branch");
        await host.StopAsync();
    }

    [Fact]
    public async Task Skip_Backend_Resolution_Without_A_State_Capability() {
        var store = new Mock<ISessionStore>();

        using var host = await NewSchemataHostAsync(
            null,
            services => services.AddSingleton(store.Object),
            endpoints => endpoints.MapGet("/session/probe", async context => {
                try {
                    _ = context.Session.GetString("count");
                    await context.Response.WriteAsync("session");
                }
                catch (InvalidOperationException) {
                    await context.Response.WriteAsync("no-session");
                }
            }));

        using var client   = host.GetTestClient();
        using var response = await client.GetAsync("/session/probe");
        response.EnsureSuccessStatusCode();
        Assert.Equal("no-session", await response.Content.ReadAsStringAsync());
        store.VerifyNoOtherCalls();
        await host.StopAsync();
    }

    [Fact]
    public async Task Host_Auth_And_Antiforgery_Enforce_A_Protected_Post_Using_The_Signed_In_Principal() {
        using var host = await NewSchemataHostAsync(
            builder => {
                builder.UseAuthentication(
                    auth => auth.AddCookie("host", options => options.Events.OnRedirectToLogin = context => {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    }),
                    options => options.DefaultScheme = "host",
                    null);
                builder.UseAntiforgery(options => options.HeaderName = "x-antiforgery");
            },
            null,
            endpoints => {
                endpoints.MapGet("/login", async context => {
                    var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "host-user")], "host"));
                    await context.SignInAsync(principal);
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                });
                endpoints.MapGet("/token", context => {
                    var token = context.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
                    return context.Response.WriteAsync(token.RequestToken!);
                }).RequireAuthorization();
                endpoints.MapPost("/write", context => {
                    if (context.Features.Get<IAntiforgeryValidationFeature>()?.IsValid != true) {
                        context.Response.StatusCode = StatusCodes.Status400BadRequest;
                        return Task.CompletedTask;
                    }
                    return context.Response.WriteAsync(context.User.Identity!.Name!);
                }).RequireAuthorization().WithMetadata(new RequireAntiforgeryTokenAttribute());
            });

        using var client = NewCookieClient(host);
        using var unauthorized = await client.GetAsync("/token");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var login = await client.GetAsync("/login");
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
        var token = await client.GetStringAsync("/token");
        using var missing = await client.PostAsync("/write", new StringContent(""));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/write") { Content = new StringContent("") };
        request.Headers.Add("x-antiforgery", token);
        using var accepted = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("host-user", await accepted.Content.ReadAsStringAsync());
    }

    private static Task<IHost> NewSchemataHostAsync(
        Action<SchemataBuilder>?      schema,
        Action<IServiceCollection>?   services,
        Action<IEndpointRouteBuilder> map
    ) {
        return new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices((context, collection) => {
                services?.Invoke(collection);
                collection.AddDistributedMemoryCache();
                collection.AddSchemata(context.Configuration, context.HostingEnvironment, builder => {
                    builder.UseRouting();
                    schema?.Invoke(builder);
                });
            })
            .Configure(app => app.UseEndpoints(map))).StartAsync();
    }

    private static HttpClient NewCookieClient(IHost host) {
        var server = host.GetTestServer();
        return new HttpClient(new CookieHandler { InnerHandler = server.CreateHandler() }) {
            BaseAddress = server.BaseAddress,
        };
    }

    private sealed class CookieHandler : DelegatingHandler
    {
        private readonly CookieContainer _container = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
            var cookie = _container.GetCookieHeader(request.RequestUri!);
            if (!string.IsNullOrEmpty(cookie)) {
                request.Headers.TryAddWithoutValidation(HeaderNames.Cookie, cookie);
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (response.Headers.TryGetValues(HeaderNames.SetCookie, out var values)) {
                foreach (var value in values) {
                    _container.SetCookies(request.RequestUri!, value);
                }
            }

            return response;
        }
    }
}
