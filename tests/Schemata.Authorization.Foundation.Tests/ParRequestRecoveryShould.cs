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
using Schemata.Authorization.Tests;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public sealed class ParRequestRecoveryShould : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();

    public void Dispose() => _services.Dispose();

    private const string ClientId   = "client-1";
    private const string Reference  = "par-reference";
    private const string RequestUri = "urn:ietf:params:oauth:request_uri:" + Reference;

    private static readonly DateTimeOffset Now = new(2026, 9, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Recover_And_Redeem_A_Valid_Par_Request_Once() {
        var app    = Application();
        var stored = Token(app, Now.AddMinutes(1));
        var tokens = Tokens(stored);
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
        var tokens  = Tokens(Token(app, Now));
        var advisor = Advisor(app, tokens);

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(Advice(), Context()));

        Assert.Equal(OAuthErrors.InvalidRequestUri, exception.Status);
        tokens.Verify(value => value.TryRedeemAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Reject_A_Par_Request_Issued_To_Another_Client() {
        var app   = Application();
        var token = Token(app, Now.AddMinutes(1));
        token.Application = "applications/client-2";
        var tokens  = Tokens(token);
        var advisor = Advisor(app, tokens);

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(Advice(), Context()));

        Assert.Equal(OAuthErrors.InvalidRequestUri, exception.Status);
        tokens.Verify(value => value.TryRedeemAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>()), Times.Never);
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
        tokens.Setup(value => value.TryRedeemAsync(token, It.IsAny<CancellationToken>()))
              .ReturnsAsync(true);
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

    private AdviceContext Advice() => new(_services);
}
