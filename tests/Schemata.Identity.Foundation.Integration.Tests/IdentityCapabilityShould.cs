using System;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Identity.Foundation;
using Schemata.Identity.Foundation.Commands;
using Schemata.Identity.Foundation.Integration.Tests.Fixtures;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Services;
using Xunit;

namespace Schemata.Identity.Foundation.Integration.Tests;

public class IdentityCapabilityShould
{
    [Theory]
    [InlineData("false", false, false)]
    [InlineData("repeat", true, false)]
    [InlineData("false", false, true)]
    [InlineData("repeat", true, true)]
    public async Task Dispatch_Registration_To_Consumer_Handler_When_Installed_Separately(string registration, bool requestedCookies, bool remote) {
        var handler = new ConsumerRegistrationHandler();
        var observer = new RegistrationObserver();

        var factory = new WebAppFactory()
            .WithSetting("Identity:Registration", registration)
            .WithServices(services => {
                services.Replace(ServiceDescriptor.Scoped<IRequestHandler<RegisterUserRequest<SchemataUser>, SignInDecision>>(_ => handler));
                services.AddSingleton<IHostSignInObserver>(observer);
            })
            .WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            using var response = await client.PostAsJsonAsync("/Authenticate/Register",
                new { email_address = "new@example.com", password = "Password123!", use_cookies = requestedCookies });

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var bearer = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(string.IsNullOrEmpty(bearer.GetProperty("access_token").GetString()));
            Assert.Equal(1, observer.Calls);
            var cookieName = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                                    .Get(IdentityConstants.ApplicationScheme).Cookie.Name + "=";
            var cookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];
            Assert.Equal(requestedCookies ? 0 : 1, cookies.Count(h => h.StartsWith(cookieName, StringComparison.Ordinal)));
            Assert.Equal("new@example.com", handler.Email);
            Assert.Equal(1, handler.Calls);

            if (remote) {
                Assert.Contains(factory.Broker!.Requests, f => f.RoutingKey == "identity.v1.register");
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Omit_Registration_When_Its_Implementation_Is_Not_Installed(bool remote) {
        var factory = new WebAppFactory()
            .WithSetting("Identity:Registration", "false")
            .WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient();
            using var response = await client.PostAsJsonAsync("/Authenticate/Register", new { email = "new@example.com", password = "Password123!" });
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            if (remote) {
                Assert.DoesNotContain("identity.v1.register", factory.Broker!.Bindings);
                Assert.Empty(factory.Broker.Requests);
            }

            using var login = await client.PostAsJsonAsync("/Authenticate/Login", new { username = "missing@example.com", password = "Password123!" });
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
            if (remote) {
                Assert.Contains(factory.Broker!.Requests, f => f.RoutingKey == "identity.v1.login");
            }
        });
    }

    private sealed class RegistrationObserver : IHostSignInObserver
    {
        public int Calls { get; private set; }

        public Task OnSigningInAsync(ClaimsPrincipal principal, ClaimsPrincipal? prior, CancellationToken ct) {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class ConsumerRegistrationHandler : IRequestHandler<RegisterUserRequest<SchemataUser>, SignInDecision>
    {
        public int Calls { get; private set; }

        public string? Email { get; private set; }

        public Task<SignInDecision> HandleAsync(
            RegisterUserRequest<SchemataUser> request, AdviceContext advice, CancellationToken ct
        ) {
            Calls++;
            Email = request.Request.EmailAddress;
            return Task.FromResult(new SignInDecision(IdentityStatus.Success,
                new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "users/registered")], "consumer")),
                null, false, request.Request.UseCookies != true));
        }
    }
}
