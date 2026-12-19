using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Tests;

public class IntrospectionHandlerShould
{
    private const string Issuer = "https://auth.example.com";

    private static readonly DateTimeOffset Now = new(2026, 8, 26, 0, 0, 0, TimeSpan.Zero);

    private static Fixture CreateFixture(string callerAppName = "test-app") {
        var opts = Options.Create(new SchemataAuthorizationOptions { Issuer = Issuer });

        var tokensMock   = new Mock<ITokenStore<SchemataToken>>(MockBehavior.Loose);
        var tokenService = TestSecurityKeys.CreateTokenService(opts.Value);

        var app        = new SchemataApplication { Uid = Guid.NewGuid(), ClientId = callerAppName };
        var clientAuth = new Mock<IClientAuthenticationService<SchemataApplication>>();
        clientAuth.Setup(c => c.AuthenticateAsync(It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<CancellationToken>(),
                                                  It.IsAny<string?>()))
                  .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> { Application = app, Method = ClientAuthMethods.ClientSecretPost, Authenticated = true });

        var services = new ServiceCollection();
        services.TryAddEnumerable(ServiceDescriptor
                                     .Scoped<IIntrospectionAdvisor<SchemataApplication>,
                                          AdviceIntrospectionTokenValidation<SchemataApplication>>());
        var sp = services.BuildServiceProvider();

        var handler = new IntrospectionHandler<SchemataApplication, SchemataSecurity, SchemataToken>(
            clientAuth.Object, tokenService, tokensMock.Object, opts);
        return new(handler, tokensMock, tokenService, sp, clientAuth);
    }

    private static SchemataToken CreateTokenEntity(
        string  referenceId,
        string? payload = null,
        string  format  = "jwt",
        string  status  = "valid",
        string? appName = "test-app",
        string  type    = TokenTypes.AccessToken,
        AuthenticationContext? authentication = null,
        string? subject = "users/u-42"
    ) {
        return new() {
            Uid         = Guid.NewGuid(),
            Type        = type,
            Application = appName,
            ReferenceId = referenceId,
            Payload     = payload,
            Format      = format,
            Status      = status,
            GrantContext = AuthorizationGrantContexts.Serialize(new() {
                Subject        = subject,
                SubjectKind    = GrantSubjectKinds.EndUser,
                Source         = GrantTypes.AuthorizationCode,
                Authentication = authentication,
            }),
            ExpireTime  = Now.AddHours(1).UtcDateTime,
        };
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Deny_An_Unadmitted_Caller_Without_Reading_The_Token_Store() {
        var fixture = CreateFixture();
        using var services = new ServiceCollection().AddSingleton<IIntrospectionAdmissionAdvisor<SchemataApplication>>(
            new AdviceIntrospectionAdmission<SchemataApplication>(Mock.Of<IApplicationManager<SchemataApplication>>()))
            .BuildServiceProvider();

        var error = await Assert.ThrowsAsync<OAuthException>(() => fixture.Handler.HandleAsync(
            new IntrospectRequest { Token = "presented-token" }, null, new(services), CancellationToken.None));

        Assert.Equal(403, error.Code);
        Assert.Equal(OAuthErrors.UnauthorizedClient, error.Status);
        fixture.Tokens.Verify(t => t.FindByReferenceIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReturnsInactive_WhenTokenNotResolved() {
        var       f       = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var       request = new IntrospectRequest { Token = "invalid-jwt-string" };

        var response = await f.Handler.HandleAsync(request, null,advice,  CancellationToken.None);

        Assert.False(response.Active);
    }

    [Fact]
    public async Task ThrowsInvalidRequest_WhenTokenEmpty() {
        var       f       = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var       request = new IntrospectRequest { Token = "" };

        var ex = await Assert.ThrowsAsync<OAuthException>(() => f.Handler.HandleAsync(
                                                              request, null,advice,  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidRequest, ex.Status);
    }

    [Fact]
    public async Task ThrowsInvalidRequest_WhenTokenWhitespace() {
        var       f       = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var       request = new IntrospectRequest { Token = "   " };

        var ex = await Assert.ThrowsAsync<OAuthException>(() => f.Handler.HandleAsync(
                                                              request, null,advice,  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidRequest, ex.Status);
    }

    [Fact]
    public async Task ReturnsActive_WhenJwtTokenResolved() {
        var f = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var claims = new List<Claim> {
            new(Claims.JwtId, Guid.NewGuid().ToString()),
            new(IdentityClaims.Subject, "users/u-42"),
            new(Claims.ClientId, "test-client"),
            new(Claims.Scope, "openid profile"),
            new(Claims.Audience, "api"),
            new(Claims.Issuer, Issuer),
        };

        var jwt    = await f.TokenService.CreateToken(claims, TimeSpan.FromHours(1));
        var entity = CreateTokenEntity(jwt, jwt);

        f.Tokens.Setup(m => m.FindByReferenceIdAsync(jwt, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        var request  = new IntrospectRequest { Token = jwt };
        var response = await f.Handler.HandleAsync(request, null,advice,  CancellationToken.None);

        Assert.True(response.Active);
        Assert.Equal("users/u-42", response.Sub);
        Assert.Equal("test-client", response.ClientId);
        Assert.Equal("openid profile", response.Scope);
        Assert.Equal(Schemes.Bearer, response.TokenType);
    }

    [Fact]
    public async Task Echoes_Acr_And_AuthTime_From_The_Token() {
        var f = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var claims = new List<Claim> {
            new(Claims.JwtId, Guid.NewGuid().ToString()),
            new(IdentityClaims.Subject, "users/u-42"),
            new(Claims.ClientId, "test-client"),
            new(Claims.Audience, "api"),
            new(Claims.Issuer, Issuer),
            // Deliberately drifted JWT view: introspection must use the persisted grant event.
            new(Claims.Acr, "urn:example:drifted"),
            new(Claims.Amr, """["sms"]"""),
            new(Claims.AuthTime, "1"),
        };

        var jwt    = await f.TokenService.CreateToken(claims, TimeSpan.FromHours(1));
        var entity = CreateTokenEntity(jwt, jwt, authentication: new(
            "urn:schemata:acr:classes:multifactor", ["pwd", "otp"], 1767225600));

        f.Tokens.Setup(m => m.FindByReferenceIdAsync(jwt, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        var request  = new IntrospectRequest { Token = jwt };
        var response = await f.Handler.HandleAsync(request, null,advice,  CancellationToken.None);

        Assert.True(response.Active);
        Assert.Equal("urn:schemata:acr:classes:multifactor", response.Acr);
        Assert.Equal(1767225600, response.AuthTime);
    }

    [Fact]
    public async Task Echoes_Nothing_When_The_Token_Carries_No_Context_Claims() {
        var f = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var claims = new List<Claim> {
            new(Claims.JwtId, Guid.NewGuid().ToString()),
            new(IdentityClaims.Subject, "users/u-42"),
            new(Claims.ClientId, "test-client"),
            new(Claims.Audience, "api"),
            new(Claims.Issuer, Issuer),
        };

        var jwt    = await f.TokenService.CreateToken(claims, TimeSpan.FromHours(1));
        var entity = CreateTokenEntity(jwt, jwt);

        f.Tokens.Setup(m => m.FindByReferenceIdAsync(jwt, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        var request  = new IntrospectRequest { Token = jwt };
        var response = await f.Handler.HandleAsync(request, null,advice,  CancellationToken.None);

        Assert.True(response.Active);
        Assert.Null(response.Acr);
        Assert.Null(response.AuthTime);
    }

    [Fact]
    public async Task ReturnsActive_WhenCallerDiffersFromTokenClient() {
        // RFC 7662 introspection callers are protected resources, with access gated
        // upstream via the ep:introspection permission.
        var f = CreateFixture("resource-server");
        var advice = new AdviceContext(f.Sp);
        var claims = new List<Claim> {
            new(Claims.JwtId, Guid.NewGuid().ToString()),
            new(IdentityClaims.Subject, "user-42"),
            new(Claims.ClientId, "other-client"),
            new(Claims.Audience, "api"),
            new(Claims.Issuer, Issuer),
        };

        var jwt    = await f.TokenService.CreateToken(claims, TimeSpan.FromHours(1));
        var entity = CreateTokenEntity(jwt, jwt, appName: "other-client");

        f.Tokens.Setup(m => m.FindByReferenceIdAsync(jwt, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        var response = await f.Handler.HandleAsync(new() { Token = jwt }, null,advice,  CancellationToken.None);

        Assert.True(response.Active);
        Assert.Equal("other-client", response.ClientId);
    }

    [Fact]
    public async Task ReturnsInactive_WhenEntityStatusNotValid() {
        var f = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var claims = new List<Claim> {
            new(Claims.JwtId, Guid.NewGuid().ToString()),
            new(IdentityClaims.Subject, "user-42"),
            new(Claims.Audience, "api"),
        };

        var jwt    = await f.TokenService.CreateToken(claims, TimeSpan.FromHours(1));
        var entity = CreateTokenEntity(jwt, jwt, "jwt", "revoked");

        f.Tokens.Setup(m => m.FindByReferenceIdAsync(jwt, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        var request  = new IntrospectRequest { Token = jwt };
        var response = await f.Handler.HandleAsync(request, null,advice,  CancellationToken.None);

        Assert.False(response.Active);
    }

    [Fact]
    public async Task Forwards_The_Assertion_And_Publishes_The_Introspection_Audience() {
        var f      = CreateFixture();
        var advice = new AdviceContext(f.Sp);

        Dictionary<string, List<string?>>? presented = null;
        string?                          audience  = null;
        f.ClientAuth.Setup(c => c.AuthenticateAsync(It.IsAny<Dictionary<string, List<string?>>?>(),
                                                    It.IsAny<Dictionary<string, List<string?>>?>(),
                                                    It.IsAny<Dictionary<string, List<string?>>?>(),
                                                    It.IsAny<CancellationToken>(),
                                                    It.IsAny<string?>()))
         .Callback((Dictionary<string, List<string?>>? _, Dictionary<string, List<string?>>? form,
                    Dictionary<string, List<string?>>? _, CancellationToken _, string? endpointAudience) => {
              presented = form;
              audience  = endpointAudience;
          })
         .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> {
              Application   = new() { Uid = Guid.NewGuid(), ClientId = "test-app" },
              Method        = ClientAuthMethods.PrivateKeyJwt,
              Authenticated = true,
          });

        var       ctx     = new AdviceContext(f.Sp);
        var request = new IntrospectRequest {
            Token               = "unknown-token",
            ClientAssertion     = "header.payload.signature",
            ClientAssertionType = ClientAssertionTypes.JwtBearer,
        };

        var response = await f.Handler.HandleAsync(request, null,advice,  CancellationToken.None);

        Assert.False(response.Active);
        Assert.NotNull(presented);
        Assert.Equal("header.payload.signature", Assert.Single(presented![Parameters.ClientAssertion]));
        Assert.Equal(ClientAssertionTypes.JwtBearer, Assert.Single(presented[Parameters.ClientAssertionType]));
        Assert.False(presented.ContainsKey(Parameters.ClientId));
        Assert.False(presented.ContainsKey(Parameters.ClientSecret));
        Assert.Equal($"{Issuer}{Endpoints.Introspect}", audience);
    }

    #region Nested type: Fixture

    private record Fixture(
        IntrospectionHandler<SchemataApplication, SchemataSecurity, SchemataToken> Handler,
        Mock<ITokenStore<SchemataToken>>                       Tokens,
        TokenService<SchemataSecurity>                                             TokenService,
        IServiceProvider                                         Sp,
        Mock<IClientAuthenticationService<SchemataApplication>>  ClientAuth
    );

    #endregion
}
