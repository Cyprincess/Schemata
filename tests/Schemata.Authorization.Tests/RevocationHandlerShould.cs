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

public class RevocationHandlerShould
{
    private const string Issuer = "https://auth.example.com";

    private static readonly DateTimeOffset Now = new(2026, 8, 26, 0, 0, 0, TimeSpan.Zero);

    private static Fixture CreateFixture() {
        var opts = Options.Create(new SchemataAuthorizationOptions { Issuer = Issuer });

        var tokensMock   = new Mock<ITokenStore<SchemataToken>>(MockBehavior.Loose);
        var tokenService = TestSecurityKeys.CreateTokenService(opts.Value);

        var app = new SchemataApplication {
            Uid           = Guid.NewGuid(),
            ClientId      = "test-app",
            Name          = "test-app",
            CanonicalName = "applications/test-app",
        };
        var clientAuth = new Mock<IClientAuthenticationService<SchemataApplication>>();
        clientAuth.Setup(c => c.AuthenticateAsync(It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<CancellationToken>(),
                                                  It.IsAny<string?>()))
                  .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> { Application = app, Method = ClientAuthMethods.ClientSecretPost, Authenticated = true });

        var services = new ServiceCollection();
        services.TryAddEnumerable(ServiceDescriptor
                                     .Scoped<IRevocationAdvisor<SchemataApplication>,
                                          AdviceRevocationTokenValidation<SchemataApplication>>());
        var sp = services.BuildServiceProvider();

        var handler = new RevocationHandler<SchemataApplication, SchemataToken>(
            clientAuth.Object, tokensMock.Object, opts);
        return new(handler, tokensMock, tokenService, sp, clientAuth);
    }

    private static SchemataToken CreateTokenEntity(
        string  referenceId,
        string  format  = "jwt",
        string  status  = "valid",
        string? appName = "applications/test-app",
        string? payload = null,
        string  type    = TokenTypes.AccessToken
    ) {
        return new() {
            Uid         = Guid.NewGuid(),
            Type        = type,
            Application = appName,
            ReferenceId = referenceId,
            Format      = format,
            Status      = status,
            Payload     = payload,
            ExpireTime  = Now.AddHours(1).UtcDateTime,
        };
    }

    [Fact]
    public async Task ThrowsInvalidRequest_WhenTokenEmpty() {
        var       f       = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var       request = new RevokeRequest { Token = "" };

        var ex = await Assert.ThrowsAsync<OAuthException>(() => f.Handler.HandleAsync(
                                                              request, null,advice,  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidRequest, ex.Status);
    }

    [Fact]
    public async Task ThrowsInvalidRequest_WhenTokenWhitespace() {
        var       f       = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var       request = new RevokeRequest { Token = "   " };

        var ex = await Assert.ThrowsAsync<OAuthException>(() => f.Handler.HandleAsync(
                                                              request, null,advice,  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidRequest, ex.Status);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Deny_An_Unadmitted_Caller_Without_Reading_The_Token_Store() {
        var fixture = CreateFixture();
        using var services = new ServiceCollection().AddSingleton<IRevocationAdmissionAdvisor<SchemataApplication>>(
            new AdviceRevocationEndpointPermission<SchemataApplication>(Mock.Of<IApplicationManager<SchemataApplication>>()))
            .BuildServiceProvider();

        var error = await Assert.ThrowsAsync<OAuthException>(() => fixture.Handler.HandleAsync(
            new RevokeRequest { Token = "presented-token" }, null, new(services), CancellationToken.None));

        Assert.Equal(403, error.Code);
        Assert.Equal(OAuthErrors.UnauthorizedClient, error.Status);
        fixture.Tokens.Verify(t => t.FindByReferenceIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DoesNotThrow_WhenTokenNotFound() {
        var f = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        f.Tokens.Setup(m => m.FindByReferenceIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
         .ReturnsAsync((SchemataToken?)null);

        var request = new RevokeRequest { Token = "unknown-token" };

        await f.Handler.HandleAsync(request, null,advice,  CancellationToken.None);

        f.Tokens.Verify(m => m.RevokeAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RevokesToken_WhenJwtTokenResolved() {
        var f = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var claims = new List<Claim> {
            new(Claims.JwtId, Guid.NewGuid().ToString()),
            new(IdentityClaims.Subject, "user-42"),
            new(Claims.Audience, "api"),
        };

        var jwt    = await f.TokenService.CreateToken(claims, TimeSpan.FromHours(1));
        var entity = CreateTokenEntity(jwt);

        f.Tokens.Setup(m => m.FindByReferenceIdAsync(jwt, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        var request = new RevokeRequest { Token = jwt };

        await f.Handler.HandleAsync(request, null,advice,  CancellationToken.None);

        f.Tokens.Verify(m => m.RevokeAsync(entity, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FallsBackToReferenceIdLookup_WhenResolverReturnsNull() {
        var       f       = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var       refId   = "opaque-ref-123";
        var       entity  = CreateTokenEntity(refId, "reference");

        f.Tokens.Setup(m => m.FindByReferenceIdAsync(refId, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        var request = new RevokeRequest { Token = refId };

        await f.Handler.HandleAsync(request, null,advice,  CancellationToken.None);

        f.Tokens.Verify(m => m.RevokeAsync(entity, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DoesNotRevoke_WhenEntityStatusRevoked() {
        var f = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var claims = new List<Claim> {
            new(Claims.JwtId, Guid.NewGuid().ToString()),
            new(IdentityClaims.Subject, "user-42"),
            new(Claims.Audience, "api"),
        };

        var jwt    = await f.TokenService.CreateToken(claims, TimeSpan.FromHours(1));
        var entity = CreateTokenEntity(jwt, "jwt", "revoked");

        f.Tokens.Setup(m => m.FindByReferenceIdAsync(jwt, It.IsAny<CancellationToken>())).ReturnsAsync(entity);

        var request = new RevokeRequest { Token = jwt };

        await f.Handler.HandleAsync(request, null,advice,  CancellationToken.None);

        f.Tokens.Verify(m => m.RevokeAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Forwards_The_Assertion_And_Publishes_The_Revocation_Audience() {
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
        var request = new RevokeRequest {
            Token               = "unknown-token",
            ClientAssertion     = "header.payload.signature",
            ClientAssertionType = ClientAssertionTypes.JwtBearer,
        };

        await f.Handler.HandleAsync(request, null,advice,  CancellationToken.None);

        Assert.NotNull(presented);
        Assert.Equal("header.payload.signature", Assert.Single(presented![Parameters.ClientAssertion]));
        Assert.Equal(ClientAssertionTypes.JwtBearer, Assert.Single(presented[Parameters.ClientAssertionType]));
        Assert.False(presented.ContainsKey(Parameters.ClientId));
        Assert.False(presented.ContainsKey(Parameters.ClientSecret));
        Assert.Equal($"{Issuer}{Endpoints.Revoke}", audience);
    }

    #region Nested type: Fixture

    private record Fixture(
        RevocationHandler<SchemataApplication, SchemataToken> Handler,
        Mock<ITokenStore<SchemataToken>>                    Tokens,
        TokenService<SchemataSecurity>                                          TokenService,
        IServiceProvider                                      Sp,
        Mock<IClientAuthenticationService<SchemataApplication>> ClientAuth
    );

    #endregion
}
