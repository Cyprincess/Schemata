using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class DeviceSecretIssuanceShould
{
    private static readonly DateTimeOffset Now = new(2026, 9, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Issue_A_Bound_Device_Secret_For_An_Eligible_Code_Exchange() {
        var app     = NativeApplication("native-client");
        var tokens  = NewTokenStore();
        var devices = new Mock<IDeviceIdResolver>();
        devices.Setup(d => d.ResolveAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync("device-1");
        var advisor = new AdviceCodeExchangeDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), tokens.Object, devices.Object, NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var exchange = CodeExchange(app, $"{Scopes.OpenId} {Scopes.DeviceSso}", "sid-1", DeviceGrant("sid-1"));

        await advisor.AdviseAsync(ctx, exchange);

        var issuance = exchange.DeviceSecret;
        Assert.NotNull(issuance);
        var prepared = Assert.IsType<SchemataToken>(issuance!.PreparedToken);
        Assert.Equal(TokenTypes.DeviceSecret, prepared.Type);
        Assert.Equal(TokenStatuses.Valid, prepared.Status);
        Assert.Equal(TokenFormats.Reference, prepared.Format);
        Assert.Equal(app.CanonicalName, prepared.Application);
        Assert.Equal("sid-1", prepared.SessionId);
        Assert.Equal("device-1", prepared.DeviceId);
        Assert.Equal(Now.UtcDateTime.AddDays(14), prepared.ExpireTime);
        Assert.Equal(prepared.ReferenceId, issuance.DeviceSecret);
        Assert.Equal("device-1", issuance.DeviceId);
        Assert.Equal(app.CanonicalName, issuance.SourceClientId);
        Assert.Equal("sid-1", issuance.SessionId);
        tokens.Verify(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                       It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()), Times.Never);
    }

    [Fact]
    public async Task Reject_Code_Exchange_Device_Secret_Issuance_Without_A_Session() {
        var app     = NativeApplication("native-client");
        var tokens  = NewTokenStore();
        var advisor = new AdviceCodeExchangeDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), tokens.Object, Mock.Of<IDeviceIdResolver>(), NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();

        var ex = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(
            new(provider), CodeExchange(app, $"{Scopes.OpenId} {Scopes.DeviceSso}", null, DeviceGrant("sid-1"))));

        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);
        tokens.Verify(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                       It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()), Times.Never);
    }

    [Fact]
    public async Task Reject_A_Device_Secret_Input_On_An_OAuth_Code_Exchange() {
        var app = NativeApplication("native-client");
        var advisor = new AdviceCodeExchangeDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), NewTokenStore().Object, Mock.Of<IDeviceIdResolver>(), NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var grant = AuthorizationGrantContexts.Create(
            "user-1", "profile", "sid-1", GrantTypes.AuthorizationCode, null, GrantProfiles.OAuth);
        var exchange = CodeExchange(app, "profile", "sid-1", grant);
        exchange.Request!.DeviceSecret = "secret-1";

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(ctx, exchange));

        Assert.Equal(OAuthErrors.InvalidRequest, exception.Status);
    }

    [Fact]
    public async Task Omit_Device_Secret_When_Device_Sso_Is_Not_Requested() {
        var app     = NativeApplication("native-client");
        var tokens  = NewTokenStore();
        var devices = new Mock<IDeviceIdResolver>();
        var advisor = new AdviceCodeExchangeDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), tokens.Object, devices.Object, NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var grant = DeviceGrant("sid-1");
        grant.Scope = Scopes.OpenId;
        var exchange = CodeExchange(app, Scopes.OpenId, "sid-1", grant);

        await advisor.AdviseAsync(ctx, exchange);

        Assert.Null(exchange.DeviceSecret);
        tokens.Verify(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                       It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()), Times.Never);
        devices.Verify(d => d.ResolveAsync(It.IsAny<ClaimsPrincipal?>(), It.IsAny<string?>(),
                                           It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Reject_Device_Sso_Without_The_Openid_Scope() {
        var app = NativeApplication("native-client");
        var advisor = new AdviceCodeExchangeDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), NewTokenStore().Object, Mock.Of<IDeviceIdResolver>(), NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();

        var grant = DeviceGrant("sid-1");
        grant.Scope = Scopes.DeviceSso;
        var exchange = CodeExchange(app, Scopes.DeviceSso, "sid-1", grant);

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(new(provider), exchange));

        Assert.Equal(OAuthErrors.InvalidScope, exception.Status);
        Assert.Null(exchange.DeviceSecret);
    }

    [Fact]
    public async Task Reject_Device_Sso_When_The_Client_Lacks_Permission() {
        var app    = NativeApplication("native-client");
        var tokens = NewTokenStore();
        var advisor = new AdviceCodeExchangeDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app, allowed: false), tokens.Object, Mock.Of<IDeviceIdResolver>(),
            NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();
        var exchange = CodeExchange(app, $"{Scopes.OpenId} {Scopes.DeviceSso}", "sid-1", DeviceGrant("sid-1"));

        var exception = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(new(provider), exchange));

        Assert.Equal(OAuthErrors.InvalidScope, exception.Status);
        Assert.Null(exchange.DeviceSecret);
        tokens.Verify(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                       It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()), Times.Never);
    }

    [Fact]
    public async Task Reuse_A_Valid_Supplied_Device_Secret_For_The_Same_Client_And_Session() {
        var app      = NativeApplication("native-client");
        var existing = DeviceSecret("secret-1", app.CanonicalName!, "sid-1", "device-old");
        var tokens   = NewTokenStore();
        tokens.Setup(t => t.FindByReferenceIdAsync("secret-1", It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        var advisor = new AdviceCodeExchangeDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), tokens.Object, Mock.Of<IDeviceIdResolver>(), NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var exchange = CodeExchange(app, $"{Scopes.OpenId} {Scopes.DeviceSso}", "sid-1", DeviceGrant("sid-1"));
        exchange.Request!.DeviceSecret = "secret-1";

        await advisor.AdviseAsync(ctx, exchange);

        var issuance = exchange.DeviceSecret;
        Assert.NotNull(issuance);
        Assert.Equal("secret-1", issuance!.DeviceSecret);
        Assert.Equal("device-old", issuance.DeviceId);
        tokens.Verify(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                       It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()), Times.Never);
    }

    [Fact]
    public async Task Replace_A_Device_Secret_From_An_Older_Authentication_Event() {
        var app      = NativeApplication("native-client");
        var existing = DeviceSecret("secret-old", app.CanonicalName!, "sid-1", "device-1");
        var tokens   = NewTokenStore();
        tokens.Setup(t => t.FindByReferenceIdAsync("secret-old", It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        var devices = new Mock<IDeviceIdResolver>();
        devices.Setup(d => d.ResolveAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync("device-1");
        var advisor = new AdviceCodeExchangeDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), tokens.Object, devices.Object, NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var current = DeviceGrant("sid-1");
        current.Authentication = new("urn:example:acr:step-up", ["pwd", "otp"], 1800000000);
        var exchange = CodeExchange(app, $"{Scopes.OpenId} {Scopes.DeviceSso}", "sid-1", current);
        exchange.Request!.DeviceSecret = "secret-old";

        await advisor.AdviseAsync(ctx, exchange);

        var issuance = exchange.DeviceSecret;
        Assert.NotNull(issuance);
        var prepared = Assert.IsType<SchemataToken>(issuance!.PreparedToken);
        Assert.NotEqual("secret-old", prepared.ReferenceId);
        var persisted = AuthorizationGrantContexts.Deserialize(prepared.GrantContext);
        Assert.Equal(current.Authentication.Acr, persisted!.Authentication!.Acr);
        Assert.Equal(current.Authentication.AuthTime, persisted.Authentication.AuthTime);
    }

    [Theory]
    [InlineData("foreign-client", "device-old")]
    [InlineData("foreign-session", "device-old")]
    [InlineData("expired", "device-old")]
    [InlineData("revoked", "device-old")]
    [InlineData("different-device", "device-new")]
    public async Task Replace_An_Unusable_Supplied_Device_Secret(string reason, string resolvedDevice) {
        var app      = NativeApplication("native-client");
        var existing = DeviceSecret("secret-old", app.CanonicalName!, "sid-1", "device-old");
        switch (reason) {
            case "foreign-client":
                existing.Application = "applications/other-client";
                break;
            case "foreign-session":
                existing.SessionId = "sid-other";
                break;
            case "expired":
                existing.ExpireTime = Now.UtcDateTime;
                break;
            case "revoked":
                existing.Status = TokenStatuses.Revoked;
                break;
        }
        var tokens = NewTokenStore();
        tokens.Setup(t => t.FindByReferenceIdAsync("secret-old", It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        var devices = new Mock<IDeviceIdResolver>();
        devices.Setup(d => d.ResolveAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(resolvedDevice);
        var advisor = new AdviceCodeExchangeDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), tokens.Object, devices.Object, NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var exchange = CodeExchange(app, $"{Scopes.OpenId} {Scopes.DeviceSso}", "sid-1", DeviceGrant("sid-1"));
        exchange.Request!.DeviceSecret = "secret-old";

        await advisor.AdviseAsync(ctx, exchange);

        var issuance = exchange.DeviceSecret;
        Assert.NotNull(issuance);
        var prepared = Assert.IsType<SchemataToken>(issuance!.PreparedToken);
        Assert.NotEqual("secret-old", prepared.ReferenceId);
        Assert.Equal(app.CanonicalName, prepared.Application);
        Assert.Equal("sid-1", prepared.SessionId);
        Assert.Equal(resolvedDevice, prepared.DeviceId);
        Assert.Equal(prepared.ReferenceId, issuance.DeviceSecret);
    }

    [Theory]
    [InlineData("superseded-generation")]
    [InlineData("offline-secret")]
    [InlineData("blank-authority")]
    public async Task Replace_A_Device_Secret_Whose_Online_Authority_No_Longer_Matches(string reason) {
        var app      = NativeApplication("native-client");
        var existing = DeviceSecret("secret-old", app.CanonicalName!, "sid-1", "device-1");
        var stored = AuthorizationGrantContexts.Deserialize(existing.GrantContext)!;
        stored.NativeSessionKind = reason == "offline-secret" ? NativeSessionKinds.Offline : NativeSessionKinds.Online;
        stored.OnlineSessionAuthority = reason == "blank-authority" ? null : "gen-old";
        existing.GrantContext = AuthorizationGrantContexts.Serialize(stored);
        var tokens = NewTokenStore();
        tokens.Setup(t => t.FindByReferenceIdAsync("secret-old", It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        var advisor = new AdviceCodeExchangeDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), tokens.Object, Mock.Of<IDeviceIdResolver>(), NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var current = DeviceGrant("sid-1");
        current.NativeSessionKind = NativeSessionKinds.Online;
        current.OnlineSessionAuthority = reason == "superseded-generation" ? "gen-new" : stored.OnlineSessionAuthority;
        var exchange = CodeExchange(app, $"{Scopes.OpenId} {Scopes.DeviceSso}", "sid-1", current);
        exchange.Request!.DeviceSecret = "secret-old";

        await advisor.AdviseAsync(ctx, exchange);

        var issuance = exchange.DeviceSecret;
        Assert.NotNull(issuance);
        var prepared = Assert.IsType<SchemataToken>(issuance!.PreparedToken);
        Assert.NotEqual("secret-old", prepared.ReferenceId);
        Assert.Equal(prepared.ReferenceId, issuance.DeviceSecret);
    }

    [Fact]
    public async Task Reuse_A_Device_Secret_From_The_Current_Online_Generation() {
        var app      = NativeApplication("native-client");
        var existing = DeviceSecret("secret-1", app.CanonicalName!, "sid-1", "device-1");
        var stored   = AuthorizationGrantContexts.Deserialize(existing.GrantContext)!;
        stored.NativeSessionKind      = NativeSessionKinds.Online;
        stored.OnlineSessionAuthority = "gen-1";
        existing.GrantContext         = AuthorizationGrantContexts.Serialize(stored);
        var tokens = NewTokenStore();
        tokens.Setup(t => t.FindByReferenceIdAsync("secret-1", It.IsAny<CancellationToken>())).ReturnsAsync(existing);
        var advisor = new AdviceCodeExchangeDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), tokens.Object, Mock.Of<IDeviceIdResolver>(), NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var current = DeviceGrant("sid-1");
        current.NativeSessionKind      = NativeSessionKinds.Online;
        current.OnlineSessionAuthority = "gen-1";
        var exchange = CodeExchange(app, $"{Scopes.OpenId} {Scopes.DeviceSso}", "sid-1", current);
        exchange.Request!.DeviceSecret = "secret-1";

        await advisor.AdviseAsync(ctx, exchange);

        var issuance = exchange.DeviceSecret;
        Assert.NotNull(issuance);
        Assert.Equal("secret-1", issuance!.DeviceSecret);
        Assert.Null(issuance.PreparedToken);
    }

    [Fact]
    public async Task Replace_A_Device_Secret_From_A_Broader_Grant_Branch() {
        var app      = NativeApplication("native-client");
        var existing = DeviceSecret("secret-wide", app.CanonicalName!, "sid-1", "device-1");
        var wide = AuthorizationGrantContexts.Deserialize(existing.GrantContext)!;
        wide.Scope = $"{Scopes.OpenId} {Scopes.DeviceSso} api.read";
        existing.GrantContext = AuthorizationGrantContexts.Serialize(wide);
        var tokens = NewTokenStore();
        tokens.Setup(t => t.ListBySessionAsync("sid-1", It.IsAny<CancellationToken>()))
              .Returns(Enumerate(existing));
        var devices = new Mock<IDeviceIdResolver>();
        devices.Setup(d => d.ResolveAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync("device-1");
        var advisor = new AdviceRefreshTokenDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), tokens.Object, devices.Object, NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var exchange = RefreshExchange(app, "sid-1", DeviceGrant("sid-1"));

        await advisor.AdviseAsync(ctx, exchange);

        var issuance = exchange.DeviceSecret;
        Assert.NotNull(issuance);
        var prepared = Assert.IsType<SchemataToken>(issuance!.PreparedToken);
        Assert.NotEqual("secret-wide", prepared.ReferenceId);
        var persisted = AuthorizationGrantContexts.Deserialize(prepared.GrantContext);
        Assert.True(ScopeParser.Parse(DeviceGrant("sid-1").Scope).SetEquals(ScopeParser.Parse(persisted!.Scope)));
    }

    [Fact]
    public async Task Reuse_An_Existing_Bound_Device_Secret_During_Refresh() {
        var app      = NativeApplication("native-client");
        var existing = DeviceSecret("secret-1", app.CanonicalName!, "sid-1", "device-1");
        var tokens   = NewTokenStore();
        tokens.Setup(t => t.ListBySessionAsync("sid-1", It.IsAny<CancellationToken>()))
              .Returns(Enumerate(existing));
        var devices = new Mock<IDeviceIdResolver>();
        devices.Setup(d => d.ResolveAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync("device-1");
        var advisor = new AdviceRefreshTokenDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), tokens.Object, devices.Object, NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var exchange = RefreshExchange(app, "sid-1", DeviceGrant("sid-1"));

        await advisor.AdviseAsync(ctx, exchange);

        var issuance = exchange.DeviceSecret;
        Assert.NotNull(issuance);
        Assert.Equal("secret-1", issuance!.DeviceSecret);
        tokens.Verify(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                       It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()), Times.Never);
    }

    [Fact]
    public async Task Issue_One_Bound_Device_Secret_When_Refresh_Has_None() {
        var app    = NativeApplication("native-client");
        var tokens = NewTokenStore();
        tokens.Setup(t => t.ListBySessionAsync("sid-1", It.IsAny<CancellationToken>()))
              .Returns(Enumerate());
        var devices = new Mock<IDeviceIdResolver>();
        devices.Setup(d => d.ResolveAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync("device-1");
        var advisor = new AdviceRefreshTokenDeviceSecret<SchemataApplication, SchemataToken>(
            ApplicationManager(app), tokens.Object, devices.Object, NativeOptions(), FixedTime());
        using var provider = new ServiceCollection().BuildServiceProvider();
        var ctx = new AdviceContext(provider);
        var exchange = RefreshExchange(app, "sid-1", DeviceGrant("sid-1"));

        await advisor.AdviseAsync(ctx, exchange);

        var issuance = exchange.DeviceSecret;
        Assert.NotNull(issuance);
        var prepared = Assert.IsType<SchemataToken>(issuance!.PreparedToken);
        Assert.Equal(app.CanonicalName, prepared.Application);
        Assert.Equal("sid-1", prepared.SessionId);
        Assert.Equal(prepared.ReferenceId, issuance.DeviceSecret);
        tokens.Verify(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                       It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()), Times.Never);
    }

    private static SchemataApplication NativeApplication(string clientId) {
        return new() {
            Uid           = Guid.NewGuid(),
            ClientId      = clientId,
            CanonicalName = $"applications/resource-{clientId}",
            GrantTypes    = [GrantTypes.AuthorizationCode, GrantTypes.RefreshToken, GrantTypes.TokenExchange],
            Scope         = $"{Scopes.DeviceSso} {Scopes.OpenId} profile",
            TokenEndpointAuthMethod = ClientAuthMethods.None,
        };
    }

    private static IApplicationManager<SchemataApplication> ApplicationManager(SchemataApplication app, bool allowed = true) {
        var manager = new Mock<IApplicationManager<SchemataApplication>>(MockBehavior.Strict);
        manager.Setup(a => a.HasScopeAsync(app, Scopes.DeviceSso, It.IsAny<CancellationToken>()))
               .ReturnsAsync(allowed);

        return manager.Object;
    }

    private static Mock<ITokenStore<SchemataToken>> NewTokenStore() {
        var store = new Mock<ITokenStore<SchemataToken>>(MockBehavior.Loose);
        store.Setup(value => value.IsFamilyActiveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(true);
        return store;
    }

    private static SchemataToken DeviceSecret(string reference, string application, string sid, string device) {
        return new() {
            Type        = TokenTypes.DeviceSecret,
            Status      = TokenStatuses.Valid,
            Format      = TokenFormats.Reference,
            ReferenceId = reference,
            Application = application,
            SessionId   = sid,
            DeviceId    = device,
            Family      = "family-1",
            GrantContext = AuthorizationGrantContexts.Serialize(new() {
                Subject        = "user-1",
                SubjectKind    = GrantSubjectKinds.EndUser,
                Profile        = GrantProfiles.OpenIdConnect,
                NativeSessionKind = NativeSessionKinds.Offline,
                Source         = GrantTypes.AuthorizationCode,
                Scope          = $"{Scopes.OpenId} {Scopes.DeviceSso}",
                FamilyEstablished = true,
                SessionId      = sid,
                Family         = "family-1",
            }),
            ExpireTime  = Now.UtcDateTime.AddHours(1),
        };
    }

    private static AuthorizationGrantContext DeviceGrant(string sid) {
        var grant = AuthorizationGrantContexts.Create(
            "user-1", $"{Scopes.OpenId} {Scopes.DeviceSso}", sid,
            GrantTypes.AuthorizationCode, null, GrantProfiles.OpenIdConnect);
        grant.Family = "family-1";
        grant.NativeSessionKind = NativeSessionKinds.Offline;
        grant.FamilyEstablished = true;
        return grant;
    }

    private static CodeExchangeContext<SchemataApplication> CodeExchange(
        SchemataApplication        app,
        string                     scope,
        string?                    sid,
        AuthorizationGrantContext? grant = null
    ) {
        return new() {
            Application = app,
            Request     = new() { Scope     = scope },
            Payload     = new() { Scope     = scope },
            CodeToken   = new() { SessionId = sid },
            Grant       = grant,
        };
    }

    private static RefreshTokenContext<SchemataApplication> RefreshExchange(
        SchemataApplication        app,
        string                     sid,
        AuthorizationGrantContext? grant = null
    ) {
        return new() {
            Application = app,
            Request     = new() { Scope = $"{Scopes.OpenId} {Scopes.DeviceSso}" },
            Token       = new() { SessionId = sid },
            Grant       = grant,
        };
    }

    private static IOptions<NativeSingleSignOnOptions> NativeOptions() {
        return Options.Create(new NativeSingleSignOnOptions());
    }

    private static async IAsyncEnumerable<SchemataToken> Enumerate(params SchemataToken[] values) {
        foreach (var value in values) {
            yield return value;
        }

        await Task.CompletedTask;
    }

    private static TimeProvider FixedTime() {
        var time = new Mock<TimeProvider>();
        time.Setup(t => t.GetUtcNow()).Returns(Now);
        return time.Object;
    }

}
