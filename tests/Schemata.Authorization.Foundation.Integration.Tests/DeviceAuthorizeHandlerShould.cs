using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class DeviceAuthorizeHandlerShould
{
    private static readonly DateTimeOffset Now = new(2026, 9, 9, 12, 0, 0, TimeSpan.Zero);

    private const string UserCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private static (DeviceAuthorizeHandler<SchemataApplication, SchemataToken> handler,
        Mock<ITokenStore<SchemataToken>> tokens,
        ServiceProvider sp,
        Mock<IClientAuthenticationService<SchemataApplication>> clientAuth) CreateHandler(SchemataApplication? application = null) {
        var opts = new SchemataAuthorizationOptions {
            Issuer             = "https://localhost", DeviceVerificationUri = "https://localhost/device", DeviceCodeLifetime = TimeSpan.FromMinutes(15),
            DeviceCodeInterval = 5,
        };

        var tokens = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                               It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()))
              .Returns(async (SchemataToken t, CancellationToken ct, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? beforeCommit) => {
                  t.Name = "assigned-" + t.Type;
                  if (beforeCommit is not null) {
                      await beforeCommit(new Mock<Schemata.Entity.Repository.IUnitOfWork>().Object, ct);
                  }
                  return t;
              });
        tokens.Setup(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<Schemata.Entity.Repository.IUnitOfWork>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync((SchemataToken t, Schemata.Entity.Repository.IUnitOfWork _, CancellationToken _) => {
                  t.Name = "assigned-" + t.Type;
                  return t;
              });

        var jsonOpts = Options.Create(new JsonSerializerOptions());

        var services = new ServiceCollection();

        var clientAuth = new Mock<IClientAuthenticationService<SchemataApplication>>();

        if (application is not null) {
            clientAuth.Setup(c => c.AuthenticateAsync(It.IsAny<Dictionary<string, List<string?>>?>(),
                                                      It.IsAny<Dictionary<string, List<string?>>?>(),
                                                      It.IsAny<Dictionary<string, List<string?>>?>(),
                                                      It.IsAny<CancellationToken>(),
                                                      It.IsAny<string?>()))
                      .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> { Application = application, Method = ClientAuthMethods.ClientSecretPost, Authenticated = true });
        }

        var sp = services.BuildServiceProvider();
        var handler = new DeviceAuthorizeHandler<SchemataApplication, SchemataToken>(
            new Mock<Schemata.Authorization.Skeleton.Managers.IApplicationManager<SchemataApplication>>().Object,
            clientAuth.Object, tokens.Object, Options.Create(opts), jsonOpts, new FakeTimeProvider(Now));
        return (handler, tokens, sp, clientAuth);
    }

    private static DeviceAuthorizeRequest CreateRequest(string? scope = null) {
        return new() { ClientId = "test-client", Scope = scope };
    }

    [Fact]
    public async Task DeviceAuthorizeAsync_WithOpenIdScope_ReturnsResponseWithDeviceCodeUserCodeVerificationUriLifetimeAndInterval() {
        var app = new SchemataApplication { Uid = Guid.NewGuid(), ClientId = "test-client" };
        var (handler, _, sp, _) = CreateHandler(app);
        using var provider = sp;
        var advice = new AdviceContext(sp);
        var result = await handler.DeviceAuthorizeAsync(CreateRequest("openid"), null, advice, CancellationToken.None);

        Assert.Equal(AuthorizationStatus.Content, result.Status);
        var response = Assert.IsType<DeviceAuthorizationResponse>(result.Data);
        Assert.NotNull(response.DeviceCode);
        Assert.NotNull(response.UserCode);
        Assert.Equal("https://localhost/device", response.VerificationUri);
        Assert.NotNull(response.VerificationUriComplete);
        Assert.Contains("?user_code=", response.VerificationUriComplete);
        Assert.Equal(900, response.ExpiresIn);
        Assert.Equal(5, response.Interval);
    }

    [Fact]
    public async Task DeviceUserCode_FollowsCrockfordAlphabetWithHyphenAtIndexFour() {
        var app = new SchemataApplication { Uid = Guid.NewGuid(), ClientId = "test-client" };
        var (handler, _, sp, _) = CreateHandler(app);
        using var provider = sp;
        var advice = new AdviceContext(sp);
        var result = await handler.DeviceAuthorizeAsync(CreateRequest(), null, advice, CancellationToken.None);

        var response = Assert.IsType<DeviceAuthorizationResponse>(result.Data);
        var code     = response.UserCode!;

        Assert.Equal(9, code.Length);
        Assert.Equal('-', code[4]);

        foreach (var c in code) {
            if (c == '-') continue;
            Assert.Contains(c, UserCodeAlphabet);
        }
    }

    [Fact]
    public async Task Creates_DeviceCodeAndUserCodeTokens() {
        var app = new SchemataApplication { Uid = Guid.NewGuid(), ClientId = "test-client", CanonicalName = "applications/test-resource" };
        var (handler, tokens, sp, _) = CreateHandler(app);
        using var provider = sp;
        var advice = new AdviceContext(sp);
        await handler.DeviceAuthorizeAsync(CreateRequest("openid"), null, advice, CancellationToken.None);

        var stored = tokens.Invocations.Select(call => Assert.IsType<SchemataToken>(call.Arguments[0])).ToArray();
        var device = Assert.Single(stored, token => token.Type == TokenTypes.DeviceCode);
        var user = Assert.Single(stored, token => token.Type == TokenTypes.UserCode);
        var payload = JsonSerializer.Deserialize<UserCodePayload>(user.Payload!);
        Assert.Equal("assigned-" + TokenTypes.DeviceCode, payload!.DeviceCodeName);
        Assert.NotEqual(device.ReferenceId, payload.DeviceCodeName);
        Assert.Equal(Now.UtcDateTime.AddMinutes(15), device.ExpireTime);
        Assert.Equal(device.ExpireTime, user.ExpireTime);
    }

    [Fact]
    public async Task Forwards_The_Assertion_And_Publishes_The_Device_Audience() {
        var app = new SchemataApplication { Uid = Guid.NewGuid(), ClientId = "test-client" };
        var (handler, _, sp, clientAuth) = CreateHandler(app);
        using var provider = sp;

        Dictionary<string, List<string?>>? presented = null;
        string?                          audience  = null;
        clientAuth.Setup(c => c.AuthenticateAsync(It.IsAny<Dictionary<string, List<string?>>?>(),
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
                       Application   = app,
                       Method        = ClientAuthMethods.PrivateKeyJwt,
                       Authenticated = true,
                   });

        var       ctx     = new AdviceContext(sp);
        var request = new DeviceAuthorizeRequest {
            ClientAssertion     = "header.payload.signature",
            ClientAssertionType = ClientAssertionTypes.JwtBearer,
            Scope               = "api",
        };

        var result = await handler.DeviceAuthorizeAsync(request, null, ctx, CancellationToken.None);

        Assert.Equal(AuthorizationStatus.Content, result.Status);
        Assert.NotNull(presented);
        Assert.Equal("header.payload.signature", Assert.Single(presented![Parameters.ClientAssertion]));
        Assert.Equal(ClientAssertionTypes.JwtBearer, Assert.Single(presented[Parameters.ClientAssertionType]));
        Assert.False(presented.ContainsKey(Parameters.ClientId));
        Assert.False(presented.ContainsKey(Parameters.ClientSecret));
        Assert.Equal($"https://localhost{Endpoints.Device}", audience);
    }
}
