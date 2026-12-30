using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Identity.Foundation.Integration.Tests.Fixtures;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Advisors;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Models;
using Schemata.Identity.Skeleton.Services;
using Xunit;

namespace Schemata.Identity.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class LoginShould
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web) {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Password_Only_Issues_One_Bearer_Response_And_Optional_Session_Cookie(bool cookies, bool remote) {
        var probe = new WorkerContextProbe();
        var factory = new WebAppFactory()
            .WithRabbitMq(remote)
            .WithWorkerServices(services => services.AddSingleton<IIdentityLoginAdvisor>(probe));
        await factory.RunAsync(async ct => {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var name = await CreateUser(factory, false);
            using var response = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = name, Password = "Valid-Pass123!", UseCookies = cookies,
            }, Wire, ct).WaitAsync(BrokerPair.Timeout, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var ticket = await ReadTicket(factory, response);
            Assert.Equal(AuthenticationContextClasses.Password, ticket.Principal.FindFirst("acr")?.Value);
            Assert.Equal("[\"pwd\"]", Assert.Single(ticket.Principal.FindAll("amr")).Value);
            var headers = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];
            var cookieOptions = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
            var applicationName = cookieOptions.Get(IdentityConstants.ApplicationScheme).Cookie.Name + "=";
            var rememberedName = cookieOptions.Get(IdentityConstants.TwoFactorRememberMeScheme).Cookie.Name + "=";
            Assert.Equal(cookies, headers.Any(h => h.StartsWith(applicationName, StringComparison.Ordinal)));
            Assert.DoesNotContain(headers, h => h.StartsWith(rememberedName, StringComparison.Ordinal));
            if (cookies) Assert.DoesNotContain(headers, h => h.StartsWith(applicationName, StringComparison.Ordinal) && h.Contains("expires=", StringComparison.OrdinalIgnoreCase));

            if (remote) {
                Assert.True(probe.Called);
                Assert.False(probe.SawHttpContext);
                await AssertBrokerHasNoSensitivePropertiesAsync(factory, "Valid-Pass123!", "identity.v1.login", 1, ct);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Correct_Password_Without_Second_Factor_Produces_Only_Pending_Identity(bool remote) {
        var factory = new WebAppFactory().WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var name = await CreateUser(factory, true);
            using var response = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest { Username = name, Password = "Valid-Pass123!" }, Wire);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.DoesNotContain("access_token", await response.Content.ReadAsStringAsync());
            var headers = response.Headers.GetValues("Set-Cookie").ToArray();
            var cookieOptions = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
            Assert.Contains(headers, h => h.StartsWith(cookieOptions.Get(IdentityConstants.TwoFactorUserIdScheme).Cookie.Name + "=", StringComparison.Ordinal));
            Assert.DoesNotContain(headers, h => h.StartsWith(cookieOptions.Get(IdentityConstants.ApplicationScheme).Cookie.Name + "=", StringComparison.Ordinal));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_Code_Completes_Multifactor_Once_And_Cannot_Be_Replayed(bool remote) {
        var factory = new WebAppFactory().WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var name = await CreateUser(factory, true);
            string code;
            using (var scope = factory.Services.CreateScope()) {
                var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
                code = Assert.Single((await users.GenerateNewTwoFactorRecoveryCodesAsync((await users.FindByNameAsync(name))!, 1))!);
            }
            var request = new LoginRequest { Username = name, Password = "Valid-Pass123!", TwoFactorRecoveryCode = code, UseCookies = true };
            using var response = await client.PostAsJsonAsync("/Authenticate/Login", request, Wire);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var ticket = await ReadTicket(factory, response);
            Assert.Equal(AuthenticationContextClasses.Multifactor, ticket.Principal.FindFirst("acr")?.Value);
            Assert.Equal("[\"pwd\",\"mfa\"]", Assert.Single(ticket.Principal.FindAll("amr")).Value);
            using var replay = await client.PostAsJsonAsync("/Authenticate/Login", request, Wire);
            Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
            Assert.DoesNotContain("access_token", await replay.Content.ReadAsStringAsync());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Login_Advisor_Veto_Prevents_Final_Credentials_And_Clears_Pending_Second_Factor_After_Valid_Recovery(bool remote) {
        using var root = new WebAppFactory().WithRabbitMq(remote);
        var factory = root.WithServices(services => services.AddScoped<IIdentityLoginAdvisor, DenyLogin>());
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var name = await CreateUser(factory, true);
            string code;
            using (var scope = factory.Services.CreateScope()) {
                var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
                code = Assert.Single((await users.GenerateNewTwoFactorRecoveryCodesAsync((await users.FindByNameAsync(name))!, 1))!);
            }
            using var response = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = name, Password = "Valid-Pass123!", TwoFactorRecoveryCode = code, UseCookies = true,
            }, Wire);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.DoesNotContain("access_token", await response.Content.ReadAsStringAsync());
            var headers = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];
            var cookieOptions = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
            var applicationName = cookieOptions.Get(IdentityConstants.ApplicationScheme).Cookie.Name + "=";
            var pendingName = cookieOptions.Get(IdentityConstants.TwoFactorUserIdScheme).Cookie.Name + "=";
            Assert.DoesNotContain(headers, h => h.StartsWith(applicationName, StringComparison.Ordinal));
            Assert.Contains(headers, h => h.StartsWith(pendingName, StringComparison.Ordinal) && h.Contains("expires=", StringComparison.OrdinalIgnoreCase));
            using var verification = factory.Services.CreateScope();
            var manager = verification.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            Assert.Equal(0, await manager.CountRecoveryCodesAsync((await manager.FindByNameAsync(name))!));
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Throwing_Login_Advisor_Veto_Clears_Pending_Second_Factor_Across_Hosts(bool remote, bool useFilter) {
        var observer = new CountingSessionObserver();
        using var root = new WebAppFactory().WithRabbitMq(remote);
        var factory = root.WithServices(services => {
            services.AddScoped<IIdentityLoginAdvisor, ThrowForbiddenLogin>();
            services.AddSingleton<IHostSignInObserver>(observer);
            if (useFilter) {
                services.Configure<MvcOptions>(options => options.Filters.Add(new HandleLoginVeto()));
            }
        });
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var name = await CreateUser(factory, true);
            string code;
            using (var scope = factory.Services.CreateScope()) {
                var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
                code = Assert.Single((await users.GenerateNewTwoFactorRecoveryCodesAsync((await users.FindByNameAsync(name))!, 1))!);
            }
            using var response = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = name, Password = "Valid-Pass123!", TwoFactorRecoveryCode = code, UseCookies = true,
            }, Wire);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(body.TryGetProperty("access_token", out _));
            Assert.Equal(0, observer.Calls);
            if (useFilter) {
                Assert.Equal("PERMISSION_DENIED", body.GetProperty("handled").GetString());
            } else {
                var error = body.GetProperty("error");
                Assert.Equal("PERMISSION_DENIED", error.GetProperty("status").GetString());
                var details = error.GetProperty("details").EnumerateArray().ToArray();
                var info = Assert.Single(details, detail => detail.TryGetProperty("metadata", out _));
                Assert.Equal("fixture.identity", info.GetProperty("domain").GetString());
                Assert.Equal("ADVISOR_DENIED", info.GetProperty("reason").GetString());
                Assert.Equal("blocked", info.GetProperty("metadata").GetProperty("decision").GetString());
                var badRequest = Assert.Single(details, detail => detail.TryGetProperty("field_violations", out _));
                var violation = Assert.Single(badRequest.GetProperty("field_violations").EnumerateArray());
                Assert.Equal("username", violation.GetProperty("field").GetString());
                Assert.Equal("ACCOUNT_NOT_ALLOWED", violation.GetProperty("reason").GetString());
                Assert.Equal("Account not allowed.", violation.GetProperty("description").GetString());
                Assert.Equal("2", Assert.Single(response.Headers.GetValues("Retry-After")));
            }

            var headers = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];
            var cookieOptions = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
            var pendingName = cookieOptions.Get(IdentityConstants.TwoFactorUserIdScheme).Cookie.Name + "=";
            var applicationName = cookieOptions.Get(IdentityConstants.ApplicationScheme).Cookie.Name + "=";
            Assert.DoesNotContain(headers, h => h.StartsWith(applicationName, StringComparison.Ordinal));
            var externalName = cookieOptions.Get(IdentityConstants.ExternalScheme).Cookie.Name + "=";
            Assert.Contains("expires=", Assert.Single(headers, h => h.StartsWith(pendingName, StringComparison.Ordinal)), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("expires=", Assert.Single(headers, h => h.StartsWith(externalName, StringComparison.Ordinal)), StringComparison.OrdinalIgnoreCase);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_Login_Does_Not_Notify_The_Host_Observer(bool remote) {
        var observer = new CountingSessionObserver();
        var factory = new WebAppFactory().WithRabbitMq(remote)
            .WithServices(services => services.AddSingleton<IHostSignInObserver>(observer));
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient();
            using var response = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = "trailing ", Password = "Valid-Pass123!", UseCookies = true,
            }, Wire);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal(0, observer.Calls);
        });
    }

    [Theory]
    [InlineData(AuthenticationContextClasses.Password, AuthenticationContextClasses.Password, false)]
    [InlineData(AuthenticationContextClasses.Multifactor + " " + AuthenticationContextClasses.Password, AuthenticationContextClasses.Multifactor, false)]
    [InlineData("urn:unknown", AuthenticationContextClasses.Multifactor, false)]
    [InlineData(AuthenticationContextClasses.Multifactor + " " + AuthenticationContextClasses.Password, AuthenticationContextClasses.Multifactor, true)]
    public async Task Authenticator_Completes_Platform_Flow_With_Observer_Evidence(string requested, string expected, bool remote) {
        var observer = new CountingSessionObserver();
        using var root = new WebAppFactory().WithRabbitMq(remote);
        var factory = root.WithServices(services => services.AddSingleton<IHostSignInObserver>(observer));
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var name = await CreateUser(factory, true);
            using (var scope = factory.Services.CreateScope()) {
                var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
                var user = (await users.FindByNameAsync(name))!;
                var store = scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
                await ((IUserAuthenticatorKeyStore<SchemataUser>)store).SetAuthenticatorKeyAsync(user, "JBSWY3DPEHPK3PXP", CancellationToken.None);
            }
            using var response = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = name, Password = "Valid-Pass123!", TwoFactorCode = AuthenticatorCode(), UseCookies = true, AcrValues = requested,
            }, Wire);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, observer.Calls);
            var bearer = await ReadTicket(factory, response);
            Assert.Equal(expected, bearer.Principal.FindFirst("acr")?.Value);
            Assert.Equal("[\"pwd\",\"otp\",\"mfa\"]", Assert.Single(bearer.Principal.FindAll("amr")).Value);
            Assert.Equal("observed-session", Assert.Single(bearer.Principal.FindAll("sid")).Value);
            var options = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
            var prefix = options.Cookie.Name + "=";
            var cookie = response.Headers.GetValues("Set-Cookie").Single(h => h.StartsWith(prefix, StringComparison.Ordinal));
            var protectedTicket = Uri.UnescapeDataString(cookie.Split(';')[0][prefix.Length..]);
            var application = Assert.IsType<AuthenticationTicket>(options.TicketDataFormat.Unprotect(protectedTicket));
            Assert.Equal("observed-session", Assert.Single(application.Principal.FindAll("sid")).Value);
            Assert.False(application.Properties.IsPersistent);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remembered_Device_Bypasses_Unused_Code_For_Matching_User_Only(bool remote) {
        var factory = new WebAppFactory().WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var alice = await CreateUser(factory, true);
            var bob   = await CreateUser(factory, true);
            string remembered;
            using (var scope = factory.Services.CreateScope()) {
                var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
                var user = (await users.FindByNameAsync(alice))!;
                var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
                var sign = scope.ServiceProvider.GetRequiredService<SignInManager<SchemataUser>>();
                sign.Context = context;
                await sign.RememberTwoFactorClientAsync(user);
                remembered = context.Response.Headers.SetCookie.Single()!.Split(';')[0];
            }
            client.DefaultRequestHeaders.Add("Cookie", remembered);

            // Remembered evidence for Alice must NOT satisfy Bob's second factor.
            using var foreign = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = bob, Password = "Valid-Pass123!",
            }, Wire);
            Assert.Equal(HttpStatusCode.Unauthorized, foreign.StatusCode);
            Assert.DoesNotContain("access_token", await foreign.Content.ReadAsStringAsync());

            // Matching user Alice bypasses second factor without claiming fresh MFA.
            using var response = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = alice, Password = "Valid-Pass123!", TwoFactorCode = "not-a-code", AcrValues = AuthenticationContextClasses.Multifactor,
            }, Wire);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var ticket = await ReadTicket(factory, response);
            Assert.Equal("[\"pwd\"]", Assert.Single(ticket.Principal.FindAll("amr")).Value);
            Assert.Equal(AuthenticationContextClasses.Password, ticket.Principal.FindFirst("acr")?.Value);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_Enforces_Ticket_Expiration_Without_Creating_Duplicate_Browser_Session(bool remote) {
        var observer = new CountingSessionObserver();
        var factory = new WebAppFactory()
            .WithRabbitMq(remote)
            .WithServices(services => services.AddSingleton<IHostSignInObserver>(observer));
        await factory.RunAsync(async ct => {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var name = await CreateUser(factory, false);

            using var login = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = name, Password = "Valid-Pass123!", UseCookies = true,
            }, Wire, ct);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            Assert.Equal(1, observer.Calls);

            using var loginJson = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
            var refreshToken = loginJson.RootElement.GetProperty("refresh_token").GetString()!;

            using var renewed = await client.PostAsJsonAsync("/Authenticate/Refresh", new RefreshRequest {
                RefreshToken = refreshToken,
            }, Wire, ct).WaitAsync(BrokerPair.Timeout, ct);
            Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
            Assert.Equal(1, observer.Calls);
            Assert.False(renewed.Headers.Contains("Set-Cookie"));

            var bearerOptions = factory.Services.GetRequiredService<IOptionsMonitor<BearerTokenOptions>>()
                                       .Get(IdentityConstants.BearerScheme);
            var liveTicket = Assert.IsType<AuthenticationTicket>(bearerOptions.RefreshTokenProtector.Unprotect(refreshToken));
            var expiredProperties = liveTicket.Properties.Clone();
            expiredProperties.ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
            var expiredToken = bearerOptions.RefreshTokenProtector.Protect(
                new AuthenticationTicket(liveTicket.Principal, expiredProperties, liveTicket.AuthenticationScheme));

            using var expired = await client.PostAsJsonAsync("/Authenticate/Refresh", new RefreshRequest {
                RefreshToken = expiredToken,
            }, Wire, ct).WaitAsync(BrokerPair.Timeout, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
            Assert.DoesNotContain("access_token", await expired.Content.ReadAsStringAsync());

            if (remote) {
                await AssertBrokerHasNoSensitivePropertiesAsync(factory, refreshToken, "identity.v1.refresh", 2, ct);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_Authenticator_Advances_Lockout_And_Locked_User_Cannot_Sign_In(bool remote) {
        var observer = new CountingSessionObserver();
        using var root = new WebAppFactory().WithRabbitMq(remote);
        var factory = root.WithServices(services => {
            services.Configure<IdentityOptions>(o => o.Lockout.MaxFailedAccessAttempts = 2);
            services.AddSingleton<IHostSignInObserver>(observer);
        });
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var name = await CreateUser(factory, true);
            for (var attempt = 0; attempt < 2; attempt++) {
                using var response = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                    Username = name, Password = "Valid-Pass123!", TwoFactorCode = "invalid",
                }, Wire);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
                Assert.DoesNotContain("access_token", await response.Content.ReadAsStringAsync());
            }
            using var scope = factory.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            Assert.True(await users.IsLockedOutAsync((await users.FindByNameAsync(name))!));
            using var locked = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = name, Password = "Valid-Pass123!",
            }, Wire);
            Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
            Assert.DoesNotContain("access_token", await locked.Content.ReadAsStringAsync());
            Assert.Equal(0, observer.Calls);
        });
    }

    [Theory]
    [InlineData("email", false)]
    [InlineData("phone", false)]
    [InlineData("account", false)]
    [InlineData("email", true)]
    public async Task Registration_Login_And_Refresh_Respect_Confirmation(string requirement, bool remote) {
        using var root = new WebAppFactory().WithRabbitMq(remote);
        var factory = root.WithServices(services => {
            services.Configure<IdentityOptions>(options => {
                options.SignIn.RequireConfirmedEmail = requirement == "email";
                options.SignIn.RequireConfirmedPhoneNumber = requirement == "phone";
                options.SignIn.RequireConfirmedAccount = requirement == "account";
            });
            services.AddSingleton<IMailSender<SchemataUser>, ConfirmationDelivery>();
            services.AddSingleton<IMessageSender<SchemataUser>, ConfirmationDelivery>();
            services.AddSingleton<IUserConfirmation<SchemataUser>, AccountApproval>();
            if (requirement == "account") {
                services.AddScoped<IIdentityRegisterUserAdvisor, ConfirmContactsOnRegistration>();
            }
        });
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient();
            const string username = "confirmation-admission";
            const string password = "Valid-Pass123!";
            using var registered = await client.PostAsJsonAsync("/Authenticate/Register", new RegisterRequest {
                Username = username, Password = password, EmailAddress = "confirm@example.com", PhoneNumber = "+15550001111",
            }, Wire);
            Assert.Equal(HttpStatusCode.Unauthorized, registered.StatusCode);
            Assert.DoesNotContain("access_token", await registered.Content.ReadAsStringAsync());

            var credentials = new LoginRequest { Username = username, Password = password };
            using var unconfirmed = await client.PostAsJsonAsync("/Authenticate/Login", credentials, Wire);
            Assert.Equal(HttpStatusCode.Unauthorized, unconfirmed.StatusCode);

            await SetConfirmationAsync(true);
            using var signedIn = await client.PostAsJsonAsync("/Authenticate/Login", credentials, Wire);
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
            using var tokens = JsonDocument.Parse(await signedIn.Content.ReadAsStringAsync());
            var refresh = new RefreshRequest { RefreshToken = tokens.RootElement.GetProperty("refresh_token").GetString()! };
            using var renewed = await client.PostAsJsonAsync("/Authenticate/Refresh", refresh, Wire);
            Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
            using var renewedTokens = JsonDocument.Parse(await renewed.Content.ReadAsStringAsync());
            var next = new RefreshRequest { RefreshToken = renewedTokens.RootElement.GetProperty("refresh_token").GetString()! };

            await SetConfirmationAsync(false);
            using var rejected = await client.PostAsJsonAsync("/Authenticate/Refresh", next, Wire);
            Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
            Assert.DoesNotContain("access_token", await rejected.Content.ReadAsStringAsync());

            async Task SetConfirmationAsync(bool confirmed) {
                using var scope = factory.Services.CreateScope();
                var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
                var stored = await users.FindByNameAsync(username);
                Assert.NotNull(stored);
                stored.EmailConfirmed = requirement == "account" || requirement == "email" && confirmed;
                stored.PhoneNumberConfirmed = requirement == "account" || requirement == "phone" && confirmed;
                stored.DisplayName = confirmed ? "Approved" : null;
                Assert.True((await users.UpdateAsync(stored)).Succeeded);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Account_Deactivated_By_Registration_Advisor_Cannot_Sign_In(bool remote) {
        using var root = new WebAppFactory().WithRabbitMq(remote);
        var factory = root.WithServices(services =>
            services.AddScoped<IIdentityRegisterAdvisor<SchemataUser>, DeactivateOnRegistration>());
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient();
            using var registered = await client.PostAsJsonAsync("/Authenticate/Register", new RegisterRequest {
                Username = "inactive-registration", Password = "Valid-Pass123!",
            }, Wire);

            Assert.Equal(HttpStatusCode.Unauthorized, registered.StatusCode);
            Assert.DoesNotContain("access_token", await registered.Content.ReadAsStringAsync());
            using var login = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = "inactive-registration", Password = "Valid-Pass123!",
            }, Wire);
            Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
            using var scope = factory.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var stored = await users.FindByNameAsync("inactive-registration");
            Assert.NotNull(stored);
            Assert.False(await users.IsAdministrativelyActiveAsync(stored));
        });
    }

    private sealed class ConfirmContactsOnRegistration : IIdentityRegisterUserAdvisor
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, SchemataUser user, RegisterRequest request,
            IHandledResponse<Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>> handled, CancellationToken ct = default) {
            user.EmailConfirmed = true;
            user.PhoneNumberConfirmed = true;
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class AccountApproval : IUserConfirmation<SchemataUser>
    {
        public Task<bool> IsConfirmedAsync(UserManager<SchemataUser> manager, SchemataUser user) {
            return Task.FromResult(user.DisplayName == "Approved");
        }
    }

    private sealed class ConfirmationDelivery : IMailSender<SchemataUser>, IMessageSender<SchemataUser>
    {
        public Task SendConfirmationCodeAsync(SchemataUser user, string destination, string code) => Task.CompletedTask;
        public Task SendPasswordResetCodeAsync(SchemataUser user, string destination, string code) => throw new NotSupportedException();
    }

    private sealed class DeactivateOnRegistration(SchemataUserManager<SchemataUser> users) : IIdentityRegisterAdvisor<SchemataUser>
    {
        public int Order => 0;

        public async Task<AdviseResult> AdviseAsync(AdviceContext context, SchemataUser user, RegisterRequest request,
            IHandledResponse<Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>> handled, CancellationToken ct = default) {
            var result = await users.SetAdministrativeActiveAsync(user, false, ct);
            return result.Succeeded ? AdviseResult.Continue : AdviseResult.Block;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Registration_Respects_Lockout_Configuration_And_Reactivation_Preserves_Lockout(bool enabled) {
        using var root = new WebAppFactory();
        using var factory = root.WithServices(services => services.Configure<IdentityOptions>(options => {
            options.Lockout.AllowedForNewUsers = enabled;
            options.Lockout.MaxFailedAccessAttempts = 2;
        }));
        using var client = factory.CreateClient();
        using var registered = await client.PostAsJsonAsync("/Authenticate/Register", new RegisterRequest {
            Username = "lockout-registration", Password = "Valid-Pass123!", PhoneNumber = "+15550001111",
        }, Wire);
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);

        for (var attempt = 0; attempt < 2; attempt++) {
            using var wrong = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = "lockout-registration", Password = "Wrong-Pass123!",
            }, Wire);
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }
        using var original = JsonDocument.Parse(await registered.Content.ReadAsStringAsync());
        var refreshToken = original.RootElement.GetProperty("refresh_token").GetString()!;
        using (var scope = factory.Services.CreateScope()) {
            var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var user = await users.FindByNameAsync("lockout-registration");
            Assert.NotNull(user);
            Assert.Equal(enabled, await users.IsLockedOutAsync(user));
            var lockoutEnd = user.LockoutEnd;
            Assert.True((await users.SetAdministrativeActiveAsync(user, false)).Succeeded);

            using var rejectedRefresh = await client.PostAsJsonAsync("/Authenticate/Refresh", new RefreshRequest {
                RefreshToken = refreshToken,
            }, Wire);
            Assert.Equal(HttpStatusCode.Unauthorized, rejectedRefresh.StatusCode);

            Assert.True((await users.SetAdministrativeActiveAsync(user, true)).Succeeded);
            using var verification = factory.Services.CreateScope();
            var persisted = await verification.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>()
                .FindByNameAsync("lockout-registration");
            Assert.NotNull(persisted);
            Assert.Equal(lockoutEnd, persisted.LockoutEnd);
        }

        using var correct = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
            Username = "lockout-registration", Password = "Valid-Pass123!",
        }, Wire);
        Assert.Equal(enabled ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, correct.StatusCode);
    }

    [Theory]
    [InlineData(false, HttpStatusCode.Unauthorized, false)]
    [InlineData(true, HttpStatusCode.InternalServerError, false)]
    [InlineData(false, HttpStatusCode.Unauthorized, true)]
    [InlineData(true, HttpStatusCode.InternalServerError, true)]
    public async Task Final_Gate_Failure_Produces_No_Application_Or_Bearer_Credentials(bool observerFailure, HttpStatusCode expected, bool remote) {
        using var root = new WebAppFactory().WithRabbitMq(remote);
        var factory = root.WithServices(services => {
            if (observerFailure) services.AddScoped<IHostSignInObserver, FailingObserver>();
            else services.AddScoped<IIdentityLoginAdvisor, ChallengeLogin>();
        });
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            var name = await CreateUser(factory, false);
            using var response = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = name, Password = "Valid-Pass123!", UseCookies = true,
            }, Wire);
            Assert.Equal(expected, response.StatusCode);
            Assert.DoesNotContain("access_token", await response.Content.ReadAsStringAsync());
            var cookies = response.Headers.TryGetValues("Set-Cookie", out var headers) ? headers : [];
            var prefix = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                                .Get(IdentityConstants.ApplicationScheme).Cookie.Name + "=";
            Assert.DoesNotContain(cookies, h => h.StartsWith(prefix, StringComparison.Ordinal));
        });
    }

    private sealed class ChallengeLogin : IIdentityLoginAdvisor
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, SchemataUser user, LoginRequest request, IHandledResponse<Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>> handled, CancellationToken ct = default) {
            handled.SetResponse(Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>.Challenge());
            return Task.FromResult(AdviseResult.Handle);
        }
    }

    private sealed class FailingObserver : IHostSignInObserver
    {
        public Task OnSigningInAsync(ClaimsPrincipal principal, ClaimsPrincipal? prior, CancellationToken ct)
            => throw new InvalidOperationException("Observer rejected sign-in.");
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task Request_Handled_Result_Controls_Issuance_And_Observers(bool success, bool requestedCookies, bool remote) {
        var observer = new CountingSessionObserver();
        using var root = new WebAppFactory().WithRabbitMq(remote);
        var factory = root.WithServices(services => {
            services.AddSingleton<IIdentityRequestAdvisor<LoginRequest, Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>>>(new HandleLogin(success));
            services.AddSingleton<IHostSignInObserver>(observer);
        });
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
            using var response = await client.PostAsJsonAsync("/Authenticate/Login", new LoginRequest {
                Username = "not-a-stored-user", Password = "not-a-password", UseCookies = requestedCookies,
            }, Wire);
            Assert.Equal(success ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal(success ? 1 : 0, observer.Calls);
            var cookieName = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                                    .Get(IdentityConstants.ApplicationScheme).Cookie.Name + "=";
            var cookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];
            Assert.Equal(success && !requestedCookies ? 1 : 0, cookies.Count(h => h.StartsWith(cookieName, StringComparison.Ordinal)));
            if (success) {
                var ticket = await ReadTicket(factory, response);
                Assert.Equal("users/external", ticket.Principal.FindFirst("sub")?.Value);
                Assert.Equal("observed-session", Assert.Single(ticket.Principal.FindAll("sid")).Value);
            } else {
                Assert.DoesNotContain("access_token", await response.Content.ReadAsStringAsync());
                Assert.False(response.Headers.Contains("Set-Cookie"));
            }
        });
    }

    private sealed class HandleLogin(bool success)
        : IIdentityRequestAdvisor<LoginRequest, Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(
            AdviceContext context,
            LoginRequest request,
            IdentityOperationExecution<Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>> execution,
            CancellationToken ct = default) {
            request.UseCookies = request.UseCookies != true;
            ((IHandledResponse<Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>>)execution).SetResponse(
                success
                    ? Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>.Success(
                        new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "users/external")], "external")))
                    : Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>.Challenge());
            return Task.FromResult(AdviseResult.Handle);
        }
    }

    private sealed class WorkerContextProbe : IIdentityLoginAdvisor
    {
        public bool Called { get; private set; }
        public bool SawHttpContext { get; private set; }
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext context,
            SchemataUser user,
            LoginRequest request,
            IHandledResponse<Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>> handled,
            CancellationToken ct = default
        ) {
            Called = true;
            SawHttpContext = context.ServiceProvider.GetService<IHttpContextAccessor>()?.HttpContext is not null;
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class CountingSessionObserver : IHostSignInObserver
    {
        public int Calls { get; private set; }

        public Task OnSigningInAsync(ClaimsPrincipal principal, ClaimsPrincipal? incoming, CancellationToken ct = default) {
            Calls++;
            ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim("sid", "observed-session"));
            return Task.CompletedTask;
        }
    }

    private sealed class HandleLoginVeto : IExceptionFilter
    {
        public void OnException(ExceptionContext context) {
            if (context.Exception is PermissionDeniedException error) {
                context.Result = new ObjectResult(new { Handled = error.Status }) { StatusCode = error.Code };
                context.ExceptionHandled = true;
            }
        }
    }

    private sealed class ThrowForbiddenLogin : IIdentityLoginAdvisor
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext context,
            SchemataUser user,
            LoginRequest request,
            IHandledResponse<Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>> handled,
            CancellationToken ct = default
        ) {
            var error = new PermissionDeniedException();
            error.Details = [
                new ErrorInfoDetail { Domain = "fixture.identity", Reason = "ADVISOR_DENIED", Metadata = new() { ["decision"] = "blocked" } },
                new BadRequestDetail { FieldViolations = [new() { Field = "username", Reason = "ACCOUNT_NOT_ALLOWED", Description = "Account not allowed." }] },
                new RetryInfoDetail { RetryDelay = TimeSpan.FromMilliseconds(1250) },
            ];
            throw error;
        }
    }

    private static async Task AssertBrokerHasNoSensitivePropertiesAsync(
        WebAppFactory factory, string secret, string expectedRoute, int expectedRequests, CancellationToken ct
    ) {
        var broker = Assert.IsType<BrokerPair>(factory.Broker);
        var frames = broker.Requests;
        var requests = frames.Where(frame => frame.RoutingKey == expectedRoute).ToArray();
        Assert.Equal(expectedRequests, requests.Length);
        foreach (var request in requests) {
            Assert.Equal(request.DeliveryTag, await broker.WaitForAckAsync(request.DeliveryTag, BrokerPair.Timeout, ct));
        }
        foreach (var frame in frames) {
            Assert.Equal("application/octet-stream", frame.Properties.ContentType);
            Assert.True(frame.Properties.Headers is null or { Count: 0 });
            Assert.DoesNotContain(secret, frame.Properties.Type ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, System.Text.Encoding.UTF8.GetString(frame.Body), StringComparison.Ordinal);
        }
    }

    private static string AuthenticatorCode() {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);
        var hash = HMACSHA1.HashData(new byte[] { 72, 101, 108, 108, 111, 33, 222, 173, 190, 239 }, counter);
        var offset = hash[^1] & 15;
        var value = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset, 4)) & 0x7fffffff;
        return (value % 1000000).ToString("D6", CultureInfo.InvariantCulture);
    }

    private sealed class SessionObserver : IHostSignInObserver
    {
        public Task OnSigningInAsync(ClaimsPrincipal principal, ClaimsPrincipal? incoming, CancellationToken ct = default) {
            ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim("sid", "observed-session"));
            return Task.CompletedTask;
        }
    }

    private static async Task<string> CreateUser(WebAppFactory factory, bool twoFactor) {
        using var scope = factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
        var user = new SchemataUser { UserName = "login-" + Guid.NewGuid().ToString("N") };
        Assert.True((await users.CreateAsync(user, "Valid-Pass123!")).Succeeded);
        if (twoFactor) {
            Assert.True((await users.ResetAuthenticatorKeyAsync(user)).Succeeded);
            Assert.True((await users.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        }
        return user.UserName;
    }

    private static async Task<AuthenticationTicket> ReadTicket(WebAppFactory factory, HttpResponseMessage response) {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var token = json.RootElement.GetProperty("access_token").GetString()!;
        var options = factory.Services.GetRequiredService<IOptionsMonitor<BearerTokenOptions>>().Get(IdentityConstants.BearerScheme);
        return Assert.IsType<AuthenticationTicket>(options.BearerTokenProtector.Unprotect(token));
    }

    private sealed class DenyLogin : IIdentityLoginAdvisor
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, SchemataUser user, LoginRequest request, IHandledResponse<Schemata.Identity.Skeleton.IdentityResult<ClaimsPrincipal>> handled, CancellationToken ct = default)
            => Task.FromResult(AdviseResult.Block);
    }
}
