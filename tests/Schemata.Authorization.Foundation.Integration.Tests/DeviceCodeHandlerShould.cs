using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Security.Skeleton.Services;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class DeviceCodeHandlerShould
{
    private static readonly DateTimeOffset Now = new(2026, 8, 26, 0, 0, 0, TimeSpan.Zero);
    private static Fixture CreateFixture(string? approvedScope = "openid profile email") {
        var jsonOpts = Options.Create(new JsonSerializerOptions());
        var app        = new SchemataApplication { Uid = Guid.NewGuid(), ClientId = "test-client" };
        var clientAuth = new Mock<IClientAuthenticationService<SchemataApplication>>();
        clientAuth.Setup(c => c.AuthenticateAsync(It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<CancellationToken>(),
                                                  It.IsAny<string?>()))
                  .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> { Application = app, Method = ClientAuthMethods.ClientSecretPost, Authenticated = true });

        var payload = JsonSerializer.Serialize(new DeviceCodePayload { Scope = approvedScope, ClientId = app.ClientId },
                                               jsonOpts.Value);

        var device = new SchemataToken {
            Uid           = Guid.NewGuid(),
            Name          = "device-1",
            Type          = TokenTypes.DeviceCode,
            Status        = TokenStatuses.Authorized,
            Application   = app.CanonicalName,
            Parent        = "user-1",
            ReferenceId   = "dev-ref",
            Payload       = payload,
            Authorization = "auth-approved",
            SessionId     = "sess-approved",
            GrantContext  = AuthorizationGrantContexts.Serialize(new() {
                Subject        = "user-1",
                SubjectKind    = GrantSubjectKinds.EndUser,
                Source         = GrantTypes.DeviceCode,
                Scope          = approvedScope,
                SessionId      = "sess-approved",
            }),
            ExpireTime    = Now.AddMinutes(10).UtcDateTime,
        };

        var tokens = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(t => t.FindByReferenceIdAsync("dev-ref", It.IsAny<CancellationToken>())).ReturnsAsync(device);
        tokens.Setup(t => t.TryRedeemAsync(device, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var services = new ServiceCollection();
        services.AddSingleton<IDeviceCodeExchangeAdvisor<SchemataApplication>>(
            new AdviceDeviceCodeExchangeValidation<SchemataApplication>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now)));
        var sp = services.BuildServiceProvider();
        var handler = new DeviceCodeHandler<SchemataApplication, SchemataToken>(
            clientAuth.Object, tokens.Object, jsonOpts);

        return new(handler, tokens, device, app, sp);
    }

    private static TokenRequest CreateRequest(string? scope = null, string deviceCode = "dev-ref") {
        return new() {
            GrantType  = GrantTypes.DeviceCode,
            ClientId   = "test-client",
            DeviceCode = deviceCode,
            Scope      = scope,
            Scopes     = ScopeParser.Parse(scope),
        };
    }

    [Fact]
    public async Task ThrowsInvalidGrant_WhenDeviceCodeEmpty() {
        var       f       = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var       request = CreateRequest(deviceCode: string.Empty);

        var ex = await Assert.ThrowsAsync<OAuthException>(() => f.Handler.HandleAsync(
                                                              request, null, null,advice,  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);
    }

    [Fact]
    public async Task ThrowsInvalidGrant_WhenDeviceCodeNotFound() {
        var       f       = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var       request = CreateRequest(deviceCode: "missing");

        var ex = await Assert.ThrowsAsync<OAuthException>(() => f.Handler.HandleAsync(
                                                              request, null, null,advice,  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);
    }

    [Fact]
    public async Task ReturnsAuthorizationPending_BeforeGrantContextExists() {
        var f = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        f.Device.Status = TokenStatuses.Valid;
        f.Device.Parent = null;
        f.Device.GrantContext = null;

        var ex = await Assert.ThrowsAsync<OAuthException>(() => f.Handler.HandleAsync(
                                                              CreateRequest(), null, null,advice,  CancellationToken.None));

        Assert.Equal(OAuthErrors.AuthorizationPending, ex.Status);
    }

    [Fact]
    public async Task UsesApprovedScope_WhenRequestScopeOmitted() {
        var       f       = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var       request = CreateRequest();

        var result = await f.Handler.HandleAsync(request, null, null,advice,  CancellationToken.None);

        Assert.NotNull(result.Properties);
        Assert.Equal("openid profile email", result.Properties![Properties.Scope]);
    }

    [Fact]
    public async Task UsesRequestScope_WhenNarrowerThanApproved() {
        var       f       = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var       request = CreateRequest("profile");

        var result = await f.Handler.HandleAsync(request, null, null,advice,  CancellationToken.None);

        Assert.Equal("profile", result.Properties![Properties.Scope]);
    }

    [Fact]
    public async Task UsesRequestScope_WhenEqualToApproved() {
        var       f       = CreateFixture("openid profile");
        var advice = new AdviceContext(f.Sp);
        var       request = CreateRequest("openid profile");

        var result = await f.Handler.HandleAsync(request, null, null,advice,  CancellationToken.None);

        Assert.Equal("openid profile", result.Properties![Properties.Scope]);
    }

    [Fact]
    public async Task ThrowsInvalidScope_WhenRequestScopeIntroducesNewScope() {
        var       f       = CreateFixture("openid profile");
        var advice = new AdviceContext(f.Sp);
        var       request = CreateRequest("openid profile email");

        var ex = await Assert.ThrowsAsync<OAuthException>(() => f.Handler.HandleAsync(
                                                              request, null, null,advice,  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidScope, ex.Status);
    }

    [Fact]
    public async Task ThrowsInvalidScope_WhenNoScopeApprovedButClientRequestsOne() {
        var       f       = CreateFixture(null);
        var advice = new AdviceContext(f.Sp);
        var       request = CreateRequest("openid");

        var ex = await Assert.ThrowsAsync<OAuthException>(() => f.Handler.HandleAsync(
                                                              request, null, null,advice,  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidScope, ex.Status);
    }

    [Fact]
    public async Task PropagatesAuthorizationNameAndSessionId_OnSuccessfulExchange() {
        var       f       = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        var       request = CreateRequest();

        var result = await f.Handler.HandleAsync(request, null, null,advice,  CancellationToken.None);

        Assert.Equal("auth-approved", result.Properties![Properties.AuthorizationName]);
        Assert.Equal("sess-approved", result.Properties![Properties.SessionId]);
        f.Tokens.Verify(value => value.TryRedeemAsync(f.Device, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ThrowsInvalidGrant_WhenConcurrentRedemptionLosesCas() {
        var f = CreateFixture();
        f.Tokens.Setup(t => t.TryRedeemAsync(f.Device, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var advice = new AdviceContext(f.Sp);

        var ex = await Assert.ThrowsAsync<OAuthException>(() => f.Handler.HandleAsync(
            CreateRequest(), null, null, advice, CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);
    }

    [Fact]
    public async Task ThrowsInvalidGrant_WhenPayloadMissing() {
        var f = CreateFixture();
        var advice = new AdviceContext(f.Sp);
        f.Device.Payload = null;

        var ex = await Assert.ThrowsAsync<OAuthException>(() => f.Handler.HandleAsync(
                                                              CreateRequest(), null, null,advice,  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);
    }

    #region Nested type: Fixture

    private record Fixture(
        DeviceCodeHandler<SchemataApplication, SchemataToken> Handler,
        Mock<ITokenStore<SchemataToken>>                    Tokens,
        SchemataToken                                         Device,
        SchemataApplication                                   App,
        IServiceProvider                                      Sp
    );

    #endregion
}
