using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Commands;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Caching.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Tests;

public class ParShould
{
    private const string ClientId   = "client-1";
    private const string Reference  = "par-reference";
    private const string RequestUri = "urn:ietf:params:oauth:request_uri:" + Reference;

    private static readonly DateTimeOffset Now = new(2026, 9, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Recover_And_Redeem_A_Valid_Par_Request_Once() {
        var app    = Application();
        var stored = Token(app, Now.AddMinutes(1));
        var tokens = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(value => value.FindByReferenceIdAsync(Reference, It.IsAny<CancellationToken>()))
              .ReturnsAsync(stored);
        tokens.Setup(value => value.TryRedeemAsync(stored, It.IsAny<CancellationToken>()))
              .ReturnsAsync(true);
        var advisor = Advisor(app, tokens);
        var authz   = Context();

        var result = await advisor.AdviseAsync(Advice(), authz);

        Assert.Equal(AdviseResult.Continue, result);
        Assert.Same(app, authz.Application);
        Assert.Equal(ClientId, authz.Request!.ClientId);
        Assert.Equal("https://client.example/callback", authz.Request.RedirectUri);
        Assert.Equal("code", authz.Request.ResponseType);
        Assert.Equal("openid profile", authz.Request.Scope);
        Assert.Equal("preserved-state", authz.Request.State);
        Assert.Equal(RequestUri, authz.Request.RequestUri);
        tokens.Verify(value => value.TryRedeemAsync(stored, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Reject_An_Already_Redeemed_Par_Request() {
        var app    = Application();
        var stored = Token(app, Now.AddMinutes(1));
        stored.Status = TokenStatuses.Redeemed;
        var tokens = Tokens(stored);
        var advisor = Advisor(app, tokens);

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(Advice(), Context()));

        Assert.Equal(OAuthErrors.InvalidRequestUri, exception.Status);
        tokens.Verify(value => value.TryRedeemAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Reject_An_Expired_Par_Request() {
        var app     = Application();
        var advisor = Advisor(app, Tokens(Token(app, Now)));

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(Advice(), Context()));

        Assert.Equal(OAuthErrors.InvalidRequestUri, exception.Status);
    }

    [Fact]
    public async Task Reject_A_Par_Request_Issued_To_Another_Client() {
        var app   = Application();
        var token = Token(app, Now.AddMinutes(1));
        token.Application = "applications/client-2";
        var advisor = Advisor(app, Tokens(token));

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(Advice(), Context()));

        Assert.Equal(OAuthErrors.InvalidRequestUri, exception.Status);
    }

    [Fact]
    public async Task Require_Par_When_The_Authorization_Server_Requires_It() {
        var app     = Application();
        var options = new PushedAuthorizationRequestsOptions { RequireForAllClients = true };
        var advisor = Advisor(app, new(), options);
        var authz = new AuthorizeContext<SchemataApplication> {
            Request = new() { ClientId = ClientId, ResponseType = "code" },
        };

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(Advice(), authz));

        Assert.Equal(OAuthErrors.InvalidRequest, exception.Status);
    }

    [Fact]
    public async Task Require_Par_When_Only_The_Client_Requires_It() {
        var app = Application();
        app.RequirePushedAuthorizationRequests = true;
        var advisor = Advisor(app, new(), new() {
            RequireForAllClients = false,
        });
        var authz = new AuthorizeContext<SchemataApplication> {
            Request = new() { ClientId = ClientId, ResponseType = "code" },
        };

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(Advice(), authz));

        Assert.Equal(OAuthErrors.InvalidRequest, exception.Status);
    }

    [Fact]
    public async Task Reject_A_Request_Containing_Request_And_Request_Uri() {
        var app     = Application();
        var advisor = Advisor(app, new());
        var authz = new AuthorizeContext<SchemataApplication> {
            Request = new() { ClientId = ClientId, Request = "request-object", RequestUri = RequestUri },
        };

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(Advice(), authz));

        Assert.Equal(OAuthErrors.InvalidRequest, exception.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Reject_Par_Handles_Without_A_Stored_Request_And_Do_Not_Redeem_Them(string? payload) {
        var application = Application();
        var token = Token(application, Now.AddMinutes(1));
        token.Payload = payload;
        var tokens = Tokens(token);
        var advisor = Advisor(application, tokens);

        var error = await Assert.ThrowsAsync<OAuthException>(() =>
            advisor.AdviseAsync(new AdviceContext(Mock.Of<IServiceProvider>()), Context()));

        Assert.Equal(OAuthErrors.InvalidRequestUri, error.Status);
        tokens.Verify(store => store.TryRedeemAsync(token, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Reject_A_Non_Par_Request_Uri() {
        var app     = Application();
        var advisor = Advisor(app, new());
        var authz = new AuthorizeContext<SchemataApplication> {
            Request = new() { ClientId = ClientId, RequestUri = "https://client.example/request.jwt" },
        };

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(Advice(), authz));

        Assert.Equal(OAuthErrors.RequestUriNotSupported, exception.Status);
    }


    [Fact]
    public async Task Store_The_Authenticated_Raw_Form_As_A_Par_Request_And_Return_Its_Handle() {
        var app  = Application();
        var form = new Dictionary<string, List<string?>> {
            [Parameters.ClientId]     = [ClientId],
            [Parameters.ClientSecret] = ["secret"],
            [Parameters.Scope]        = ["openid profile"],
        };
        var client = new Mock<IClientAuthenticationService<SchemataApplication>>();
        client.Setup(value => value.AuthenticateAsync(null, form, null, It.IsAny<CancellationToken>(), It.IsAny<string?>()))
              .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> { Application = app, Method = ClientAuthMethods.ClientSecretPost, Authenticated = true });
        SchemataToken? stored = null;
        var tokens = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(value => value.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                               It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()))
              .Callback((SchemataToken? token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => stored = token)
              .ReturnsAsync((SchemataToken? token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => token!);
        var server = new SchemataAuthorizationOptions { Issuer = "https://issuer.example" };
        var options = new PushedAuthorizationRequestsOptions { Lifetime = TimeSpan.FromSeconds(90) };
        var services = new ServiceCollection();
        var apps = AddParAdmission(services, app, server);
        var handler = new ParHandler<SchemataApplication, SchemataToken>(
            apps,
            client.Object,
            tokens.Object,
            Options.Create(server),
            Options.Create(options),
            Options.Create(new JsonSerializerOptions()),
            new FakeTimeProvider(Now));
        using var provider = services.BuildServiceProvider();
        var advice  = new AdviceContext(provider);
        var request = new AuthorizeRequest {
            ClientId     = ClientId,
            RedirectUri  = "https://client.example/callback",
            ResponseType = "code",
            Scope        = "openid profile",
            State        = "state-1",
        };

        var result = await handler.ParAsync(request, form, null, advice, CancellationToken.None);

        Assert.Equal(AuthorizationStatus.Content, result.Status);
        var response = Assert.IsType<PushedAuthorizationResponse>(result.Data);
        Assert.StartsWith("urn:ietf:params:oauth:request_uri:", response.RequestUri);
        Assert.Equal(90, response.ExpiresIn);
        Assert.NotNull(stored);
        Assert.Equal(TokenTypes.ParRequest, stored.Type);
        Assert.Equal(TokenTypes.ParRequest, stored.Provider);
        Assert.Equal(TokenStatuses.Valid, stored.Status);
        Assert.Equal(TokenFormats.Reference, stored.Format);
        Assert.Equal(response.RequestUri!["urn:ietf:params:oauth:request_uri:".Length..], stored.ReferenceId);
        Assert.Equal(app.CanonicalName, stored.Application);
        Assert.Equal(Now.UtcDateTime.AddSeconds(90), stored.ExpireTime);
        var payload = JsonSerializer.Deserialize<AuthorizeRequest>(stored.Payload!);
        Assert.Equal(ClientId, payload!.ClientId);
        Assert.Equal("https://client.example/callback", payload.RedirectUri);
        Assert.Equal("openid profile", payload.Scope);
        Assert.Equal("state-1", payload.State);
        client.Verify(value => value.AuthenticateAsync(null, form, null, It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task Store_The_Bound_Dpop_Thumbprint_As_Par_Payload_When_Proof_Header_Is_Present() {
        var app  = Application();
        var form = new Dictionary<string, List<string?>> {
            [Parameters.ClientId]     = [ClientId],
            [Parameters.ClientSecret] = ["secret"],
            [Parameters.Scope]        = ["openid profile"],
        };
        var (proof, jkt) = DpopProofForParEndpoint();
        var headers = new Dictionary<string, List<string?>> { [Headers.Dpop] = [proof] };
        var server  = new SchemataAuthorizationOptions { Issuer = "https://issuer.example" };
        var issuer  = server.Issuer;
        var client  = new Mock<IClientAuthenticationService<SchemataApplication>>();
        client.Setup(value => value.AuthenticateAsync(null, form, headers, It.IsAny<CancellationToken>(), It.IsAny<string?>()))
              .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> { Application = app, Method = ClientAuthMethods.ClientSecretPost, Authenticated = true });
        SchemataToken? stored = null;
        var tokens = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(value => value.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                               It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()))
              .Callback((SchemataToken? token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => stored = token)
              .ReturnsAsync((SchemataToken? token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => token!);
        var proofs = new DPopProofValidator<SchemataToken>(ParCache(), new Mock<ITokenStore<SchemataToken>>().Object, Options.Create(new DPopOptions()), new FakeTimeProvider(Now));
        var advisor = new AdvicePushedAuthorizeDpopJkt<SchemataApplication, SchemataToken>(proofs, Options.Create(server));
        var services = new ServiceCollection();
        var apps = AddParAdmission(services, app, server);
        services.AddSingleton(proofs);
        services.AddSingleton<IPushedAuthorizeAdvisor<SchemataApplication>>(advisor);

        using var provider = services.BuildServiceProvider();
        var advice  = new AdviceContext(provider);
        var options = new PushedAuthorizationRequestsOptions { Lifetime = TimeSpan.FromSeconds(90) };
        var handler = new ParHandler<SchemataApplication, SchemataToken>(
            apps,
            client.Object,
            tokens.Object,
            Options.Create(server),
            Options.Create(options),
            Options.Create(new JsonSerializerOptions()),
            new FakeTimeProvider(Now));
        var request = new AuthorizeRequest {
            ClientId     = ClientId,
            RedirectUri  = "https://client.example/callback",
            ResponseType = "code",
            Scope        = "openid profile",
            State        = "state-1",
        };

        var result = await handler.ParAsync(request, form, headers, advice, CancellationToken.None);

        Assert.Equal(AuthorizationStatus.Content, result.Status);
        Assert.NotNull(stored);
        var payload = JsonSerializer.Deserialize<AuthorizeRequest>(stored!.Payload!);
        Assert.Equal(jkt, payload!.DpopJkt);
    }

    private static (string Proof, string Jkt) DpopProofForParEndpoint() {
        var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q  = ec.ExportParameters(false).Q;
        var jwk = new Dictionary<string, object> {
            ["kty"] = "EC",
            ["crv"] = "P-256",
            ["x"]   = Base64UrlEncoder.Encode(q.X!),
            ["y"]   = Base64UrlEncoder.Encode(q.Y!),
        };
        var claims = new Dictionary<string, object> {
            ["jti"] = Guid.NewGuid().ToString(),
            ["htm"] = "POST",
            ["htu"] = "https://issuer.example/Connect/Par",
            ["iat"] = Now.ToUnixTimeSeconds(),
        };
        var proof = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor {
            TokenType              = TokenMediaTypes.DpopJwt,
            Claims                 = claims,
            SigningCredentials     = new(new ECDsaSecurityKey(ec), "ES256"),
            AdditionalHeaderClaims = new Dictionary<string, object> { ["jwk"] = jwk },
        });
        var canonical = $"{{\"crv\":\"P-256\",\"kty\":\"EC\",\"x\":\"{Base64UrlEncoder.Encode(q.X!)}\",\"y\":\"{Base64UrlEncoder.Encode(q.Y!)}\"}}";
        var jkt = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        return (proof, jkt);
    }

    private static ICacheProvider ParCache() {
        var store = new Dictionary<string, byte[]>();
        var cache = new Mock<ICacheProvider>();
        cache.Setup(value => value.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((string key, CancellationToken _) => store.TryGetValue(key, out var b) ? b : null);
        cache.Setup(
                 value => value.TryAddAsync(
                     It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                     It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, byte[] value, CacheEntryOptions _, CancellationToken _) => store.TryAdd(key, value));
        return cache.Object;
    }

    private static AdviceAuthorizeRequestUri<SchemataApplication, SchemataToken> Advisor(
        SchemataApplication app,
        Mock<ITokenStore<SchemataToken>> tokens,
        PushedAuthorizationRequestsOptions? options = null
    ) {
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
apps.SetupTypedMetadata();
        apps.Setup(value => value.FindByClientIdAsync(ClientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(app);
        return new(
            apps.Object,
            tokens.Object,
            Options.Create(options ?? new PushedAuthorizationRequestsOptions()),
            Options.Create(new JsonSerializerOptions()),
            new FakeTimeProvider(Now));
    }

    private static Mock<ITokenStore<SchemataToken>> Tokens(SchemataToken token) {
        var tokens = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(value => value.FindByReferenceIdAsync(Reference, It.IsAny<CancellationToken>()))
              .ReturnsAsync(token);
        return tokens;
    }

    private static SchemataApplication Application() {
        return new() {
            Uid           = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            ClientId      = ClientId,
            CanonicalName = "applications/" + ClientId,
        };
    }

    private static SchemataToken Token(SchemataApplication app, DateTimeOffset expiry) {
        return new() {
            Uid         = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            Application = app.CanonicalName,
            Provider    = TokenTypes.ParRequest,
            Type        = TokenTypes.ParRequest,
            Status      = TokenStatuses.Valid,
            Format      = TokenFormats.Reference,
            ReferenceId = Reference,
            ExpireTime  = expiry.UtcDateTime,
            Payload = JsonSerializer.Serialize(new AuthorizeRequest {
                ClientId     = ClientId,
                RedirectUri  = "https://client.example/callback",
                ResponseType = "code",
                Scope        = "openid profile",
                State        = "preserved-state",
            }),
        };
    }

    private static AuthorizeContext<SchemataApplication> Context() {
        return new() { Request = new() { ClientId = ClientId, RequestUri = RequestUri } };
    }

    [Fact]
    public async Task Dispatch_Only_Pushed_Advisors_And_Ignore_Interactive_Authorize_Advisors() {
        var app  = Application();
        var form = new Dictionary<string, List<string?>> {
            [Parameters.ClientId]     = [ClientId],
            [Parameters.ClientSecret] = ["secret"],
        };
        var client = new Mock<IClientAuthenticationService<SchemataApplication>>();
        client.Setup(value => value.AuthenticateAsync(null, form, null, It.IsAny<CancellationToken>(), It.IsAny<string?>()))
              .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> { Application = app, Method = ClientAuthMethods.ClientSecretPost, Authenticated = true });
        var tokens = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(value => value.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                               It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()))
              .ReturnsAsync((SchemataToken? token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => token!);

        var pushedAdvisor = new Mock<IPushedAuthorizeAdvisor<SchemataApplication>>();
        pushedAdvisor.SetupGet(a => a.Order).Returns(0);
        pushedAdvisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<AuthorizeContext<SchemataApplication>>(), It.IsAny<CancellationToken>()))
                     .ReturnsAsync(AdviseResult.Continue);

        var interactiveAdvisor = new Mock<IAuthorizeAdvisor<SchemataApplication>>(MockBehavior.Strict);
        var interactiveRequestAdvisor = new Mock<IAuthorizeRequestAdvisor<SchemataApplication>>(MockBehavior.Strict);

        var server = new SchemataAuthorizationOptions { Issuer = "https://issuer.example" };
        var services = new ServiceCollection();
        var apps = AddParAdmission(services, app, server);
        services.AddSingleton(pushedAdvisor.Object);
        services.AddSingleton(interactiveAdvisor.Object);
        services.AddSingleton(interactiveRequestAdvisor.Object);
        using var provider = services.BuildServiceProvider();

        var options = new PushedAuthorizationRequestsOptions { Lifetime = TimeSpan.FromSeconds(90) };
        var handler = new ParHandler<SchemataApplication, SchemataToken>(
            apps,
            client.Object,
            tokens.Object,
            Options.Create(server),
            Options.Create(options),
            Options.Create(new JsonSerializerOptions()),
            new FakeTimeProvider(Now));

        var result = await handler.ParAsync(
            new() { ClientId = ClientId, RedirectUri = "https://client.example/callback", ResponseType = "code", Scope = "openid" },
            form, null, new AdviceContext(provider), CancellationToken.None);

        Assert.Equal(AuthorizationStatus.Content, result.Status);
        pushedAdvisor.Verify(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<AuthorizeContext<SchemataApplication>>(), It.IsAny<CancellationToken>()), Times.Once);
        interactiveAdvisor.VerifyNoOtherCalls();
        interactiveRequestAdvisor.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Pushed_Prompt_And_Claims_Advisors_Validate_Syntax_Without_Session_Checks() {
        var prompt = new AdvicePushedAuthorizePrompt<SchemataApplication>();
        var claims = new AdvicePushedAuthorizeClaims<SchemataApplication>();
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var authz = new AuthorizeContext<SchemataApplication> {
            Application = Application(),
            Request = new() {
                ClientId = ClientId,
                Prompt = PromptValues.None,
                MaxAge = "300",
                GrantProfile = GrantProfiles.OpenIdConnect,
                Claims = """{"id_token":{"sub":{"value":"expected-sub"}}}""",
            },
        };

        Assert.Equal(AdviseResult.Continue, await prompt.AdviseAsync(ctx, authz));
        Assert.Equal(AdviseResult.Continue, await claims.AdviseAsync(ctx, authz));
        Assert.NotNull(authz.Request.RequestedClaims);
    }

    private static IApplicationManager<SchemataApplication> AddParAdmission(
        IServiceCollection services, SchemataApplication app, SchemataAuthorizationOptions options
    ) {
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.SetupTypedMetadata();
        app.ResponseTypes = [ResponseTypes.Code];
        app.Scope = "openid profile";
        options.AllowedResponseTypes.Add(ResponseTypes.Code);
        apps.Setup(manager => manager.FindByClientIdAsync(ClientId, It.IsAny<CancellationToken>())).ReturnsAsync(app);
        apps.Setup(manager => manager.ValidateRedirectUriAsync(app, "https://client.example/callback", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        services.AddSingleton(new Mock<AuthorizeEndpoint>().Object);
        services.AddSingleton(apps.Object);
        services.AddSingleton(Options.Create(options));
        services.AddScoped<IPushedAuthorizeAdvisor<SchemataApplication>, AdviceAuthorizeClientAndRedirect<SchemataApplication>>();
        services.AddScoped<IPushedAuthorizeAdvisor<SchemataApplication>, AdviceAuthorizeGrantProfile<SchemataApplication>>();
        return apps.Object;
    }

    private static AdviceContext Advice() {
        return new(new ServiceCollection().BuildServiceProvider());
    }
}
