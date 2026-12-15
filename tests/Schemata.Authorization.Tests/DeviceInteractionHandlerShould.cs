using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Exceptions;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Security.Skeleton.Services;
using Schemata.Authorization.Skeleton.Models;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;
using Schemata.Authorization.Skeleton.Services;

namespace Schemata.Authorization.Tests;

public class DeviceInteractionHandlerShould
{
    private static readonly DateTime Anchor = new(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);

    private static readonly TimeProvider Clock = new FixedClock(Anchor);

    private static Fixture CreateFixture() {
        var jsonOpts = Options.Create(new JsonSerializerOptions());
        var authOpts = Options.Create(new SchemataAuthorizationOptions { SessionIdClaimType = "sid" });

        var app = new SchemataApplication {
            Uid           = Guid.NewGuid(),
            ClientId      = "device-client",
            Name          = "device-client",
            CanonicalName = "applications/device-client",
            ClientName    = "Device Client",
            DisplayNames  = new() { ["zh-Hans"] = "设备客户端" },
            Description   = "Signs in on a TV.",
            Descriptions  = new() { ["zh-Hans"] = "在电视上登录。" },
        };
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
apps.SetupTypedMetadata();
        apps.Setup(a => a.FindByClientIdAsync("device-client", It.IsAny<CancellationToken>())).ReturnsAsync(app);

        var devicePayload = JsonSerializer.Serialize(
            new DeviceCodePayload { Scope = "openid profile", ClientId = "device-client" }, jsonOpts.Value);

        var device = new SchemataToken {
            Uid         = Guid.NewGuid(),
            Name        = "device-1",
            Type        = TokenTypes.DeviceCode,
            Status      = TokenStatuses.Valid,
            ReferenceId = "dev-ref",
            Payload     = devicePayload,
            ExpireTime  = Anchor.AddMinutes(10),
        };

        var userCodePayload = JsonSerializer.Serialize(
            new UserCodePayload {
                DeviceCodeName = device.Name, Scope = "openid profile", ClientId = "device-client",
            }, jsonOpts.Value);

        var userCode = new SchemataToken {
            Uid         = Guid.NewGuid(),
            Name        = "user-1",
            Type        = TokenTypes.UserCode,
            Status      = TokenStatuses.Valid,
            ReferenceId = "user-ref",
            Payload     = userCodePayload,
            ExpireTime  = Anchor.AddMinutes(10),
        };

        var tokens = new Mock<ITokenStore<SchemataToken>>();
        tokens.Setup(t => t.FindByReferenceIdAsync("user-ref", It.IsAny<CancellationToken>())).ReturnsAsync(userCode);
        tokens.Setup(t => t.FindByNameAsync(device.Name!, It.IsAny<CancellationToken>())).ReturnsAsync(device);

        var openid = new SchemataScope {
            Uid          = Guid.NewGuid(),
            Name         = "openid",
            DisplayName  = "Sign you in",
            DisplayNames = new() { ["zh-Hans"] = "登录" },
            Description  = "Confirms who you are.",
            Descriptions = new() { ["zh-Hans"] = "确认你的身份。" },
        };

        var scopes = new Mock<IScopeManager<SchemataScope>>();
        scopes.Setup(s => s.ListAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
              .Returns(ToAsync(openid));
        var authzMgr = new Mock<IAuthorizationManager<SchemataAuthorization>>();
        authzMgr.Setup(m => m.CreateAsync(It.IsAny<SchemataAuthorization>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((SchemataAuthorization a, CancellationToken _) => {
                     a.Name          = "auth-generated";
                     a.CanonicalName = "authorizations/auth-generated";
                     return a;
                 });

        var handler
            = new DeviceInteractionHandler<SchemataApplication, SchemataAuthorization, SchemataScope, SchemataToken>(
                apps.Object, tokens.Object, scopes.Object, authzMgr.Object, authOpts, jsonOpts, Clock);

        return new(handler, tokens, authzMgr, device, userCode);
    }

    private static async IAsyncEnumerable<SchemataScope> ToAsync(params SchemataScope[] rows) {
        foreach (var row in rows) {
            yield return row;
            await Task.CompletedTask;
        }
    }

    private static ClaimsPrincipal CreatePrincipal(string subject = "users/u-42", string sid = "sess-99") {
        return new(new ClaimsIdentity([new(IdentityClaims.Subject, subject), new("sid", sid)], "test"));
    }

    [Fact]
    public async Task CreatesAuthorization_AndBindsToDeviceToken_OnApprove() {
        var f         = CreateFixture();
        var principal = CreatePrincipal(sid: "sess-xyz");

        await Assert.ThrowsAsync<NoContentException>(() => f.Handler.ApproveAsync(
                                                         new() { UserCode = "user-ref" }, principal, "https://auth",
                                                         CancellationToken.None));

        var createInvocation = Assert.Single(f.AuthzMgr.Invocations,
                                             i => i.Method.Name == nameof(IAuthorizationManager<>.CreateAsync));
        var created = Assert.IsType<SchemataAuthorization>(createInvocation.Arguments[0]);
        Assert.Equal("applications/device-client", created.Application);
        Assert.Equal("users/u-42", created.Subject);
        Assert.Equal("openid profile", created.Scopes);
        Assert.Equal(TokenStatuses.Valid, created.Status);

        Assert.Equal("authorizations/auth-generated", f.Device.Authorization);
        Assert.Equal("sess-xyz", f.Device.SessionId);
        Assert.Equal("users/u-42", f.Device.Parent);
        Assert.Equal(TokenStatuses.Authorized, f.Device.Status);
    }

    [Fact]
    public async Task CarriesEveryLabelOfTheApplicationAndScopes_OnGetDetails() {
        var f = CreateFixture();

        var result = await f.Handler.GetDetailsAsync(new() { UserCode = "user-ref" }, "https://auth",
                                                     CancellationToken.None);

        var response = Assert.IsType<InteractionResponse>(result.Data);

        var client = Assert.IsType<ApplicationResponse>(response.Application);
        Assert.Equal("Device Client", client.DisplayName);
        Assert.Equal("设备客户端", client.DisplayNames!["zh-Hans"]);
        Assert.Equal("Signs in on a TV.", client.Description);
        Assert.Equal("在电视上登录。", client.Descriptions!["zh-Hans"]);

        var scope = Assert.Single(response.Scopes);
        Assert.Equal("openid", scope.Name);
        Assert.Equal("Sign you in", scope.DisplayName);
        Assert.Equal("登录", scope.DisplayNames!["zh-Hans"]);
        Assert.Equal("Confirms who you are.", scope.Description);
        Assert.Equal("确认你的身份。", scope.Descriptions!["zh-Hans"]);
    }

    [Fact]
    public async Task DoesNotCreateAuthorization_WhenSubjectMissing() {
        var f         = CreateFixture();
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));

        await Assert.ThrowsAsync<OAuthException>(() => f.Handler.ApproveAsync(
                                                     new() { UserCode = "user-ref" }, principal, "https://auth",
                                                     CancellationToken.None));

        Assert.DoesNotContain(f.AuthzMgr.Invocations,
                              i => i.Method.Name == nameof(IAuthorizationManager<>.CreateAsync));
    }

    #region Nested type: Fixture

    private record Fixture(
        DeviceInteractionHandler<SchemataApplication, SchemataAuthorization, SchemataScope, SchemataToken> Handler,
        Mock<ITokenStore<SchemataToken>>                                                                 Tokens,
        Mock<IAuthorizationManager<SchemataAuthorization>>                                                 AuthzMgr,
        SchemataToken                                                                                      Device,
        SchemataToken                                                                                      UserCode
    );

    #endregion

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() { return now; }
    }
}
