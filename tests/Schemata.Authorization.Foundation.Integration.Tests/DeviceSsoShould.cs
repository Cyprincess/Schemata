using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Advice;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Managers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Entity.Repository;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Authorization.Tests;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class DeviceSsoShould
{
    private const string Issuer = "https://issuer.example";
    private static readonly DateTimeOffset Now = new(2026, 9, 9, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Return_Device_Secret_Only_With_An_Id_Token_And_Bind_Its_Hash_And_Session() {
        var options = new SchemataAuthorizationOptions { Issuer = Issuer, AccessTokenFormat = TokenFormats.Jwt };
        var issuer  = TestSecurityKeys.CreateTokenService(options, time: FixedTime());
        var app     = NativeApplication("native-client");
        var apps    = new Mock<IApplicationManager<SchemataApplication>>();
        apps.SetupTypedMetadata();
        apps.Setup(a => a.FindByClientIdAsync(app.ClientId, It.IsAny<CancellationToken>())).ReturnsAsync(app);
        var tokens = NewTokenStore();
        tokens.Setup(t => t.PublishFamilyAsync(
                         It.IsAny<string>(), It.IsAny<IReadOnlyCollection<SchemataToken>>(),
                         It.IsAny<bool>(), It.IsAny<CancellationToken>(),
                         It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>())).ReturnsAsync(true);
        tokens.Setup(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                               It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()))
              .ReturnsAsync((SchemataToken token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => token);
        using var provider = new ServiceCollection()
                            .AddSingleton<IClaimsAdvisor>(new AdviceClaimsAudience(Options.Create(options)))
                            .AddSingleton<IDestinationAdvisor>(new AdviceDestinationSubject())
                            .BuildServiceProvider();
        var service = new AuthorizationSignInService<SchemataApplication, SchemataSecurity, SchemataToken>(
            Options.Create(options), Options.Create(new JsonSerializerOptions()), issuer,
            apps.Object, tokens.Object, provider, FixedTime());
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new(IdentityClaims.Subject, "user-1"),
            new(Claims.ClientId, app.ClientId!),
        ], "grant"));

        var grant = AuthorizationGrantContexts.Create("user-1", $"{Scopes.OpenId} {Scopes.DeviceSso}",
            "sid-1", GrantTypes.AuthorizationCode, null, GrantProfiles.OpenIdConnect);
        grant.Family = "family-1";
        grant.FamilyEstablished = true;
        grant.NativeSessionKind = null;

        var issued = await service.IssueAsync(principal, new Dictionary<string, string?> {
            [Properties.GrantType] = GrantTypes.AuthorizationCode,
            [Properties.Scope]     = $"{Scopes.OpenId} {Scopes.DeviceSso}",
            [Properties.SessionId] = "sid-1",
            [Properties.DeviceSecret] = "device-secret-1",
            [Properties.GrantProfile] = GrantProfiles.OpenIdConnect,
            [Properties.GrantContext] = AuthorizationGrantContexts.Serialize(grant),
        }, AuthorizationSignInResponseKind.Token);

        Assert.NotNull(issued.Token);
        Assert.Equal("device-secret-1", issued.Token.DeviceSecret);
        Assert.NotNull(issued.Token.IdToken);
        var idToken = new JsonWebTokenHandler().ReadJsonWebToken(issued.Token.IdToken);
        await using var context = await issuer.BeginSigningAsync();
        Assert.True(idToken.TryGetPayloadValue<string>(Claims.DsHash, out var dsHash));
        Assert.True(idToken.TryGetPayloadValue<string>(Claims.SessionId, out var sessionId));
        Assert.Equal(TokenService<SchemataSecurity>.ComputeHash("device-secret-1", context.Signing), dsHash);
        Assert.Equal("sid-1", sessionId);
    }

    [Fact]
    public async Task Include_The_Session_In_An_Id_Token_Without_Issuing_A_Device_Secret() {
        var options = new SchemataAuthorizationOptions { Issuer = Issuer, AccessTokenFormat = TokenFormats.Jwt };
        var issuer = TestSecurityKeys.CreateTokenService(options, time: FixedTime());
        var app = NativeApplication("native-client");
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.SetupTypedMetadata();
        apps.Setup(a => a.FindByClientIdAsync(app.ClientId, It.IsAny<CancellationToken>())).ReturnsAsync(app);
        var tokens = NewTokenStore();
        tokens.Setup(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                               It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()))
              .ReturnsAsync((SchemataToken token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => token);
        using var provider = new ServiceCollection()
                            .AddSingleton<IClaimsAdvisor>(new AdviceClaimsAudience(Options.Create(options)))
                            .AddSingleton<IDestinationAdvisor>(new AdviceDestinationSubject())
                            .BuildServiceProvider();
        var service = new AuthorizationSignInService<SchemataApplication, SchemataSecurity, SchemataToken>(
            Options.Create(options), Options.Create(new JsonSerializerOptions()), issuer,
            apps.Object, tokens.Object, provider, FixedTime());
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new(IdentityClaims.Subject, "user-1"),
            new(Claims.ClientId, app.ClientId!),
        ], "grant"));
        var grant = AuthorizationGrantContexts.Create(
            "user-1", Scopes.OpenId, "sid-1", GrantTypes.AuthorizationCode, null, GrantProfiles.OpenIdConnect);

        var issued = await service.IssueAsync(principal, new Dictionary<string, string?> {
            [Properties.GrantType] = GrantTypes.TokenExchange,
            [Properties.Scope] = Scopes.OpenId,
            [Properties.SessionId] = "sid-1",
            [Properties.GrantProfile] = GrantProfiles.OpenIdConnect,
            [Properties.GrantContext] = AuthorizationGrantContexts.Serialize(grant),
        }, AuthorizationSignInResponseKind.Token);

        Assert.NotNull(issued.Token?.IdToken);
        var idToken = new JsonWebTokenHandler().ReadJsonWebToken(issued.Token.IdToken);
        Assert.Equal("sid-1", idToken.Claims.Single(claim => claim.Type == Claims.SessionId).Value);
        Assert.Null(issued.Token.DeviceSecret);
        Assert.DoesNotContain(idToken.Claims, claim => claim.Type == Claims.DsHash);
    }

    [Fact]
    public async Task Return_A_Canonical_SignIn_For_A_Valid_Native_Sso_Profile() {
        using var fixture = await NativeExchangeFixture();
        fixture.Request.Resource = ["https://resource.example/api"];

        var result = await fixture.Handler.HandleAsync(fixture.Target, fixture.Request, null,new AdviceContext(fixture.Services),  CancellationToken.None);

        Assert.Equal(AuthorizationStatus.SignIn, result.Status);
        Assert.Equal("user-1", result.Principal!.FindFirstValue(IdentityClaims.Subject));
        Assert.Equal(fixture.Target.ClientId, result.Principal!.FindFirstValue(Claims.ClientId));
        Assert.Equal(GrantTypes.TokenExchange, result.Properties![Properties.GrantType]);
        Assert.Equal("openid profile", result.Properties[Properties.Scope]);
        Assert.Equal("sid-1", result.Properties[Properties.SessionId]);
        Assert.Equal("https://resource.example/api", result.Properties[Properties.Resources]);
        Assert.Equal(TokenTypeUris.AccessToken, result.Properties[Properties.IssuedTokenType]);
        Assert.Empty(fixture.Created);
    }

    [Fact]
    public async Task NativeExchange_Accepts_Encrypted_Jwe_Id_Token_Using_Inner_Signing_Algorithm() {
        var options = new SchemataAuthorizationOptions { Issuer = Issuer };
        var issuer = TestSecurityKeys.CreateTokenService(options, encryption: true, time: FixedTime());
        var source = NativeApplication("source-client");
        var target = NativeApplication("target-client");
        var secret = DeviceSecret("device-secret-1", source.CanonicalName!, "sid-1", "device-1");
        await using var context = await issuer.BeginSigningAsync();
        var issuedAt = FixedTime().GetUtcNow();
        var jweIdToken = issuer.CreateToken(context, context.Signing, [
            new(IdentityClaims.Subject, "user-1"),
            new(Claims.Audience, source.ClientId!),
            new(Claims.DsHash, TokenService<SchemataSecurity>.ComputeHash(secret.ReferenceId!, context.Signing)),
            new(Claims.SessionId, "sid-1"),
        ], issuedAt, issuedAt + TimeSpan.FromHours(1), encrypt: true);

        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.SetupTypedMetadata();
        apps.Setup(a => a.FindByClientIdAsync(source.ClientId, It.IsAny<CancellationToken>())).ReturnsAsync(source);
        apps.Setup(a => a.FindByClientIdAsync(target.ClientId, It.IsAny<CancellationToken>())).ReturnsAsync(target);
        apps.Setup(a => a.HasScopeAsync(source, Scopes.DeviceSso, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        apps.Setup(a => a.HasScopeAsync(target, Scopes.DeviceSso, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var tokens = NewTokenStore();
        tokens.Setup(t => t.FindByReferenceIdAsync(secret.ReferenceId, It.IsAny<CancellationToken>())).ReturnsAsync(secret);
        tokens.Setup(t => t.ListBySessionAsync("sid-1", It.IsAny<CancellationToken>()))
              .Returns(Enumerate(new SchemataToken {
                  Type = TokenTypes.AccessToken, Status = TokenStatuses.Valid, SessionId = "sid-1",
                  Application = source.CanonicalName, Parent = "user-1", ExpireTime = Now.UtcDateTime.AddHours(1),
              }));
        using var services = new ServiceCollection().BuildServiceProvider();
        var authorizations = new Mock<IAuthorizationManager<SchemataAuthorization>>();
        authorizations.Setup(a => a.ListAsync("user-1", target.CanonicalName, It.IsAny<CancellationToken>()))
            .Returns(Enumerate(new SchemataAuthorization {
                Application = target.CanonicalName, Subject = "user-1", Status = TokenStatuses.Valid,
                Type = AuthorizationTypes.Permanent, Scopes = "openid profile",
            }));

        var handler = new NativeSsoTokenExchangeHandler<SchemataApplication, SchemataAuthorization, SchemataSecurity, SchemataToken>(
            tokens.Object, issuer, apps.Object, Options.Create(options), services,
            authorizations.Object, new ExplicitConsentModelProvider(), FixedTime());

        var result = await handler.HandleAsync(target, new() {
            SubjectToken = jweIdToken,
            SubjectTokenType = TokenTypeUris.IdToken,
            ActorToken = secret.ReferenceId,
            ActorTokenType = TokenTypeUris.DeviceSecret,
            RequestedTokenType = TokenTypeUris.AccessToken,
            Audience = [Issuer],
            Scope = "openid profile",
            Scopes = ScopeParser.Parse("openid profile"),
        }, null, new AdviceContext(services), CancellationToken.None);

        Assert.Equal(AuthorizationStatus.SignIn, result.Status);
    }

    [Fact]
    public async Task Reject_Native_Sso_When_Target_Registration_Has_Scopes_But_No_Consent() {
        using var fixture = await NativeExchangeFixture(targetConsent: false);
        var error = await Assert.ThrowsAsync<OAuthException>(() => fixture.Handler.HandleAsync(
            fixture.Target, fixture.Request, null,new AdviceContext(fixture.Services),  CancellationToken.None));
        Assert.Equal(OAuthErrors.InteractionRequired, error.Status);
        Assert.Empty(fixture.Created);
    }

    [Fact]
    public async Task Accept_Independent_Target_Consent_Beyond_Source_Registration() {
        using var fixture = await NativeExchangeFixture();
        fixture.Source.Scope = "openid device_sso";
        var result = await fixture.Handler.HandleAsync(fixture.Target, fixture.Request, null,new AdviceContext(fixture.Services),  CancellationToken.None);
        Assert.Equal(AuthorizationStatus.SignIn, result.Status);
        Assert.Equal("openid profile", result.Properties![Properties.Scope]);
    }

    [Fact]
    public async Task Require_Target_Consent_For_Default_Persisted_Source_Scopes() {
        using var fixture = await NativeExchangeFixture();
        fixture.Request.Scope = null;
        var error = await Assert.ThrowsAsync<OAuthException>(() => fixture.Handler.HandleAsync(
            fixture.Target, fixture.Request, null,new AdviceContext(fixture.Services),  CancellationToken.None));
        Assert.Equal(OAuthErrors.InteractionRequired, error.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_Native_Sso_Exchange_With_Multiple_Audiences(bool duplicate) {
        using var fixture = await NativeExchangeFixture();
        fixture.Request.Audience = [Issuer, duplicate ? Issuer : "https://other.example"];
        var error = await Assert.ThrowsAsync<OAuthException>(() => fixture.Handler.HandleAsync(
            fixture.Target, fixture.Request, null,new AdviceContext(fixture.Services),  CancellationToken.None));
        Assert.Equal(OAuthErrors.InvalidGrant, error.Status);
        fixture.Tokens.Verify(t => t.FindByReferenceIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Reject_Native_Sso_Audience_With_A_Case_Insensitive_Collection() {
        using var fixture = await NativeExchangeFixture();
        fixture.Request.Audience = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Issuer.ToUpperInvariant() };
        var error = await Assert.ThrowsAsync<OAuthException>(() => fixture.Handler.HandleAsync(
            fixture.Target, fixture.Request, null,new AdviceContext(fixture.Services),  CancellationToken.None));
        Assert.Equal(OAuthErrors.InvalidGrant, error.Status);
    }

    [Fact]
    public async Task Reject_Native_Sso_Exchange_With_An_Unknown_Device_Secret() {
        using var fixture = await NativeExchangeFixture();
        fixture.Tokens.Setup(t => t.FindByReferenceIdAsync("device-secret-1", It.IsAny<CancellationToken>()))
               .ReturnsAsync((SchemataToken?)null);

        var ex = await Assert.ThrowsAsync<OAuthException>(() => fixture.Handler.HandleAsync(
            fixture.Target, fixture.Request, null,new AdviceContext(fixture.Services),  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);
        Assert.Empty(fixture.Created);
    }

    [Fact]
    public async Task Reject_Native_Sso_Exchange_When_The_Id_Token_Signature_Is_Invalid() {
        using var fixture = await NativeExchangeFixture();
        var token = fixture.Request.SubjectToken!;
        var start = token.LastIndexOf('.') + 1;
        fixture.Request.SubjectToken = token[..start] + (token[start] == 'A' ? 'B' : 'A') + token[(start + 1)..];

        var ex = await Assert.ThrowsAsync<OAuthException>(() => fixture.Handler.HandleAsync(
            fixture.Target, fixture.Request, null,new AdviceContext(fixture.Services),  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);
        Assert.Empty(fixture.Created);
    }

    [Fact]
    public async Task Reject_Native_Sso_Exchange_When_The_Device_Secret_Hash_Does_Not_Match() {
        using var fixture = await NativeExchangeFixture(dsHash: "wrong-hash");

        var ex = await Assert.ThrowsAsync<OAuthException>(() => fixture.Handler.HandleAsync(
            fixture.Target, fixture.Request, null,new AdviceContext(fixture.Services),  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);
        Assert.Empty(fixture.Created);
    }

    [Fact]
    public async Task Reject_Native_Sso_Exchange_When_The_Offline_Family_Is_Invalid() {
        using var fixture = await NativeExchangeFixture();
        fixture.Tokens.Setup(t => t.IsFamilyActiveAsync("family-1", It.IsAny<CancellationToken>()))
               .ReturnsAsync(false);

        var exception = await Assert.ThrowsAsync<OAuthException>(() => fixture.Handler.HandleAsync(
            fixture.Target, fixture.Request, null,new AdviceContext(fixture.Services),  CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidGrant, exception.Status);
        Assert.Empty(fixture.Created);
    }

    [Fact]
    public async Task Accept_Native_Sso_With_An_Expired_Id_Hint_While_The_Offline_Family_Is_Active() {
        using var fixture = await NativeExchangeFixture(expiredId: true);

        var result = await fixture.Handler.HandleAsync(fixture.Target, fixture.Request, null,new AdviceContext(fixture.Services),  CancellationToken.None);

        Assert.Equal(AuthorizationStatus.SignIn, result.Status);
        Assert.Equal("user-1", result.Principal!.FindFirstValue(IdentityClaims.Subject));
    }

    [Theory]
    [InlineData(false, true)]

    [InlineData(true, false)]
    public async Task Reject_Native_Sso_Exchange_When_Either_Client_Lacks_Permission(
        bool sourcePermitted,
        bool targetPermitted
    ) {
        using var fixture = await NativeExchangeFixture(sourcePermitted: sourcePermitted, targetPermitted: targetPermitted);

        var ex = await Assert.ThrowsAsync<OAuthException>(() => fixture.Handler.HandleAsync(
            fixture.Target, fixture.Request, null,new AdviceContext(fixture.Services),  CancellationToken.None));

        Assert.Equal(OAuthErrors.UnauthorizedClient, ex.Status);
        Assert.Empty(fixture.Created);
    }


    [Fact]
    public async Task Route_Token_Exchange_To_The_Composite_Registration_Before_The_Subject_Fallback() {
        var target = NativeApplication("target-client");
        var options = ServerOptions();
        var apps   = new Mock<IApplicationManager<SchemataApplication>>();
        apps.SetupTypedMetadata();
        var tokens = NewTokenStore();
        tokens.Setup(t => t.FindByReferenceIdAsync("missing-secret", It.IsAny<CancellationToken>()))
              .ReturnsAsync((SchemataToken?)null);
        using var nativeServices = new ServiceCollection().BuildServiceProvider();
        var native = new NativeSsoTokenExchangeHandler<SchemataApplication, SchemataAuthorization, SchemataSecurity, SchemataToken>(
            tokens.Object,
            TestSecurityKeys.CreateTokenService(new() { Issuer = Issuer }, time: FixedTime()),
            apps.Object,
            options,
            nativeServices,
            Mock.Of<IAuthorizationManager<SchemataAuthorization>>(), new ExplicitConsentModelProvider(),
            FixedTime());
        var fallback = new Mock<ITokenExchangeHandler<SchemataApplication>>();
        fallback.Setup(f => f.HandleAsync(It.IsAny<SchemataApplication>(), It.IsAny<TokenRequest>(),
                                           It.IsAny<ClaimsPrincipal?>(),It.IsAny<AdviceContext>(),  It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("fallback selected"));
        var clientApps = new Mock<IApplicationManager<SchemataApplication>>();
        clientApps.Setup(a => a.FindByClientIdAsync(target.ClientId, It.IsAny<CancellationToken>()))
                  .ReturnsAsync(target);
        var authenticator = new NoneAuthentication<SchemataApplication>(clientApps.Object, options);
        var auth = new ClientAuthenticationService<SchemataApplication>([authenticator], new(), clientApps.Object);
        using var provider = new ServiceCollection()
                            .AddKeyedSingleton<ITokenExchangeHandler<SchemataApplication>>(
                                $"{TokenTypeUris.IdToken}|{TokenTypeUris.AccessToken}", native)
                            .AddKeyedSingleton(TokenTypeUris.IdToken, fallback.Object)
                            .BuildServiceProvider();
        var handler = new TokenExchangeHandler<SchemataApplication>(auth, provider);
        var advice = new AdviceContext(provider);
        var request = new TokenRequest {
            GrantType          = GrantTypes.TokenExchange,
            ClientId          = target.ClientId,
            SubjectToken      = "signed-id-token",
            SubjectTokenType  = TokenTypeUris.IdToken,
            ActorToken        = "missing-secret",
            ActorTokenType    = TokenTypeUris.DeviceSecret,
            RequestedTokenType = TokenTypeUris.AccessToken,
            Audience          = [Issuer],
        };

        var ex = await Assert.ThrowsAsync<OAuthException>(() => handler.HandleAsync(request, null, null, advice, CancellationToken.None));

        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);
        fallback.Verify(f => f.HandleAsync(It.IsAny<SchemataApplication>(), It.IsAny<TokenRequest>(),
                                            It.IsAny<ClaimsPrincipal?>(),It.IsAny<AdviceContext>(),  It.IsAny<CancellationToken>()), Times.Never);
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

    private static IOptions<NativeSingleSignOnOptions> NativeOptions() {
        return Options.Create(new NativeSingleSignOnOptions());
    }

    private static IOptions<SchemataAuthorizationOptions> ServerOptions() {
        return Options.Create(new SchemataAuthorizationOptions { Issuer = Issuer });
    }

    private static TimeProvider FixedTime() {
        var time = new Mock<TimeProvider>();
        time.Setup(t => t.GetUtcNow()).Returns(Now);
        return time.Object;
    }

    private static async Task<NativeFixture> NativeExchangeFixture(
        string? dsHash = null,
        bool sourcePermitted = true,
        bool targetPermitted = true,
        bool expiredId = false,
        bool targetConsent = true
    ) {
        var options = new SchemataAuthorizationOptions { Issuer = Issuer };
        var time = new Mock<TimeProvider>();
        time.Setup(t => t.GetUtcNow()).Returns(expiredId ? Now.AddHours(-2) : Now);
        var issuer  = TestSecurityKeys.CreateTokenService(options, time: time.Object);
        var source  = NativeApplication("source-client");
        var target  = NativeApplication("target-client");
        var secret  = DeviceSecret("device-secret-1", source.CanonicalName!, "sid-1", "device-1");
        secret.Family = "family-1";
        var secretGrant = AuthorizationGrantContexts.Deserialize(secret.GrantContext)!;
        secretGrant.Family = secret.Family;
        secretGrant.FamilyEstablished = true;
        secret.GrantContext = AuthorizationGrantContexts.Serialize(secretGrant);
        await using var context = await issuer.BeginSigningAsync();
        var issuedAt = time.Object.GetUtcNow();
        var idToken = issuer.CreateToken(context, context.Signing, [
            new(IdentityClaims.Subject, "user-1"),
            new(Claims.Audience, source.ClientId!),
            new(Claims.DsHash, dsHash ?? TokenService<SchemataSecurity>.ComputeHash(secret.ReferenceId!, context.Signing)),
            new(Claims.SessionId, "sid-1"),
        ], issuedAt, issuedAt + TimeSpan.FromHours(1));
        time.Setup(t => t.GetUtcNow()).Returns(Now);
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.SetupTypedMetadata();
        apps.Setup(a => a.FindByClientIdAsync(source.ClientId, It.IsAny<CancellationToken>())).ReturnsAsync(source);
        apps.Setup(a => a.FindByClientIdAsync(target.ClientId, It.IsAny<CancellationToken>())).ReturnsAsync(target);
        // The permitted toggles act on the typed scope metadata the runtime actually checks.
        apps.Setup(a => a.HasScopeAsync(source, Scopes.DeviceSso, It.IsAny<CancellationToken>()))
            .ReturnsAsync(sourcePermitted);
        apps.Setup(a => a.HasScopeAsync(target, Scopes.DeviceSso, It.IsAny<CancellationToken>()))
            .ReturnsAsync(targetPermitted);
        var tokens = NewTokenStore();
        tokens.Setup(t => t.FindByReferenceIdAsync(secret.ReferenceId, It.IsAny<CancellationToken>()))
              .ReturnsAsync(secret);
        tokens.Setup(t => t.ListBySessionAsync("sid-1", It.IsAny<CancellationToken>()))
              .Returns(Enumerate(new SchemataToken {
                  Type = TokenTypes.AccessToken, Status = TokenStatuses.Valid, SessionId = "sid-1",
                  Application = source.CanonicalName, Parent = "user-1", ExpireTime = Now.UtcDateTime.AddHours(1),
              }));
        var created = new List<SchemataToken>();
        tokens.Setup(t => t.CreateAsync(It.IsAny<SchemataToken>(), It.IsAny<CancellationToken>(),
                                               It.IsAny<Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>?>()))
              .Callback((SchemataToken token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => created.Add(token))
              .ReturnsAsync((SchemataToken token, CancellationToken _, Func<Schemata.Entity.Repository.IUnitOfWork, CancellationToken, Task>? _) => token);
        var services = new ServiceCollection().BuildServiceProvider();
        var authorizations = new Mock<IAuthorizationManager<SchemataAuthorization>>();
        authorizations.Setup(a => a.ListAsync("user-1", target.CanonicalName, It.IsAny<CancellationToken>()))
            .Returns(Enumerate(targetConsent ? new[] { new SchemataAuthorization {
                Application = target.CanonicalName, Subject = "user-1", Status = TokenStatuses.Valid,
                Type = AuthorizationTypes.Permanent, Scopes = "openid profile",
            } } : Array.Empty<SchemataAuthorization>()));
        var handler = new NativeSsoTokenExchangeHandler<SchemataApplication, SchemataAuthorization, SchemataSecurity, SchemataToken>(
            tokens.Object, issuer, apps.Object, Options.Create(options), services,
            authorizations.Object, new ExplicitConsentModelProvider(), FixedTime());
        var request = new TokenRequest {
            SubjectToken      = idToken,
            SubjectTokenType  = TokenTypeUris.IdToken,
            ActorToken        = secret.ReferenceId,
            ActorTokenType    = TokenTypeUris.DeviceSecret,
            RequestedTokenType = TokenTypeUris.AccessToken,
            Audience          = [Issuer],
            Scope             = "openid profile",
            Scopes            = ScopeParser.Parse("openid profile"),
        };
        return new(handler, tokens, source, target, request, created, services);
    }

    private sealed record NativeFixture(
        NativeSsoTokenExchangeHandler<SchemataApplication, SchemataAuthorization, SchemataSecurity, SchemataToken> Handler,
        Mock<ITokenStore<SchemataToken>> Tokens,
        SchemataApplication Source,
        SchemataApplication Target,
        TokenRequest Request,
        List<SchemataToken> Created,
        ServiceProvider Services
    ) : IDisposable
    {
        public void Dispose() => Services.Dispose();
    }

    private static async IAsyncEnumerable<T> Enumerate<T>(params T[] values) {
        foreach (var value in values) {
            yield return value;
        }
        await Task.CompletedTask;
    }
}