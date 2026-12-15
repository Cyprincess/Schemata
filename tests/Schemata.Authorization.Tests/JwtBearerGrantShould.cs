using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Tests;

public class JwtBearerGrantShould
{
    private const string Issuer   = "https://localhost";
    private const string Identity = "https://jwt-idp.example.com";
    private const string Subject  = "mailto:mike@example.com";

    private static readonly DateTimeOffset Now = new(2026, 8, 26, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Accept_A_Trusted_Assertion_And_Issue_Tokens_For_Its_Subject() {
        using var rsa = RSA.Create(2048);
        var (handler, sp, _) = CreateHandler(
            application: CreateApplication(["s:api:read"]),
            trustedIssuer: (Identity, new RsaSecurityKey(rsa)));
        var advice = new AdviceContext(sp);
        var request = CreateRequest(Mint(rsa), scope: "api:read");

        var result = await handler.HandleAsync(request, null, null,advice,  CancellationToken.None);

        Assert.Equal(AuthorizationStatus.SignIn, result.Status);
        var principal = result.Principal!;
        Assert.Equal(Subject, principal.FindFirstValue(IdentityClaims.Subject));
        Assert.Equal("test-client", principal.FindFirstValue(Claims.ClientId));
        Assert.Equal(GrantTypes.JwtBearer, result.Properties![Properties.GrantType]);
        Assert.Equal("api:read", result.Properties[Properties.Scope]);
    }

    [Fact]
    public async Task Reject_An_Assertion_From_An_Untrusted_Issuer() {
        using var rsa = RSA.Create(2048);
        var (handler, sp, _) = CreateHandler(trustedIssuer: (null, null));
        var advice = new AdviceContext(sp);
        var request = CreateRequest(Mint(rsa));

        var ex = await Assert.ThrowsAsync<OAuthException>(() => handler.HandleAsync(
                                                             request, null, null,advice,  CancellationToken.None));
        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);
    }

    [Fact]
    public async Task Reject_An_Assertion_Signed_With_A_Key_Other_Than_The_Trusted_One() {
        using var rsa  = RSA.Create(2048);
        using var evil = RSA.Create(2048);
        var (handler, sp, _) = CreateHandler(trustedIssuer: (Identity, new RsaSecurityKey(rsa)));
        var advice = new AdviceContext(sp);
        var request = CreateRequest(Mint(evil));

        var ex = await Assert.ThrowsAsync<OAuthException>(() => handler.HandleAsync(
                                                             request, null, null,advice,  CancellationToken.None));
        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);
    }

    [Fact]
    public async Task Not_Poison_The_Replay_Slots_When_A_Forged_Assertion_Is_Rejected() {
        using var rsa  = RSA.Create(2048);
        using var evil = RSA.Create(2048);
        var burned = false;
        var slots  = new Mock<ITokenStore<SchemataToken>>();
        slots.Setup(
                value => value.GetOrCreateAsync(
                    It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                    It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync((string? parent, string provider, string name, string? marker, TimeSpan _, CancellationToken _) => {
                    if (burned) {
                        return new() { Value = "pre-existing" };
                    }

                    burned = true;
                    return new() { Parent = parent, Provider = provider, Key = name, Value = marker };
                });
        var (handler, sp, _) = CreateHandler(
            application: CreateApplication(["s:api:read"]),
            trustedIssuer: (Identity, new RsaSecurityKey(rsa)),
            slots: slots);
        var advice = new AdviceContext(sp);
        var jti     = Guid.NewGuid().ToString("n");
        var forged  = Mint(evil, jti: jti);
        var trusted = Mint(rsa, jti: jti);

        var ex = await Assert.ThrowsAsync<OAuthException>(
            () => handler.HandleAsync(CreateRequest(forged), null, null, advice, CancellationToken.None));
        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);

        var result = await handler.HandleAsync(CreateRequest(trusted), null, null,advice,  CancellationToken.None);

        Assert.Equal(AuthorizationStatus.SignIn, result.Status);
    }

    [Fact]
    public async Task Reject_A_Missing_Assertion() {
        var (handler, sp, _) = CreateHandler();
        var advice = new AdviceContext(sp);
        var request = CreateRequest(assertion: null);

        var ex = await Assert.ThrowsAsync<OAuthException>(() => handler.HandleAsync(
                                                             request, null, null,advice,  CancellationToken.None));
        Assert.Equal(OAuthErrors.InvalidRequest, ex.Status);
    }

    [Fact]
    public async Task Reject_A_Replayed_Assertion() {
        using var rsa = RSA.Create(2048);
        var slots = new Mock<ITokenStore<SchemataToken>>();
        slots.Setup(
                value => value.GetOrCreateAsync(
                    It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                    It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
           .ReturnsAsync(new SchemataToken { Value = "pre-existing" });
        var (handler, sp, _) = CreateHandler(
            application: CreateApplication(["s:api:read"]),
            trustedIssuer: (Identity, new RsaSecurityKey(rsa)),
            slots: slots);
        var advice = new AdviceContext(sp);
        var request = CreateRequest(Mint(rsa));

        var ex = await Assert.ThrowsAsync<OAuthException>(() => handler.HandleAsync(
                                                             request, null, null,advice,  CancellationToken.None));
        Assert.Equal(OAuthErrors.InvalidGrant, ex.Status);
    }

    [Fact]
    public async Task Reject_A_Scope_Beyond_The_Client_Permissions() {
        using var rsa = RSA.Create(2048);
        var (handler, sp, manager) = CreateHandler(
            application: CreateApplication(["s:api:read"]),
            trustedIssuer: (Identity, new RsaSecurityKey(rsa)));
        var advice = new AdviceContext(sp);
        var request = CreateRequest(Mint(rsa), scope: "api:write");

        var ex = await Assert.ThrowsAsync<OAuthException>(() => handler.HandleAsync(
                                                             request, null, null,advice,  CancellationToken.None));
        Assert.Equal(OAuthErrors.InvalidScope, ex.Status);
    }

    [Fact]
    public async Task Reject_A_Client_Without_The_Grant_Permission() {
        using var rsa = RSA.Create(2048);
        var (handler, sp, manager) = CreateHandler(
            application: CreateApplication(["s:api:read"]),
            trustedIssuer: (Identity, new RsaSecurityKey(rsa)));
        var advice = new AdviceContext(sp);
        manager.Setup(m => m.HasGrantTypeAsync(It.IsAny<SchemataApplication?>(), GrantTypes.JwtBearer, It.IsAny<CancellationToken>()))
               .ReturnsAsync(false);

        var request = CreateRequest(Mint(rsa));

        var ex = await Assert.ThrowsAsync<OAuthException>(() => handler.HandleAsync(
                                                             request, null, null,advice,  CancellationToken.None));
        Assert.Equal(OAuthErrors.UnauthorizedClient, ex.Status);
    }

    [Fact]
    public void Map_Password_Grant_And_None_Response_Flow_To_EndUser_Kind() {
        Assert.Equal(GrantSubjectKinds.EndUser, AuthorizationGrantContexts.KindOf("users/u-1", GrantTypes.Password));
        var noneSource = AuthorizationGrantContexts.SourceForResponseTypes(
            new HashSet<string>(StringComparer.Ordinal) { ResponseTypes.None });
        Assert.Equal(ResponseTypes.None, noneSource);
        Assert.Equal(GrantSubjectKinds.EndUser, AuthorizationGrantContexts.KindOf("users/u-1", noneSource));
    }

    [Fact]
    public async Task Classify_Service_Principal_When_Sub_Equals_ClientId_And_Allow_Custom_Override() {
        using var rsa = RSA.Create(2048);
        var (handler, sp, _) = CreateHandler(
            application: CreateApplication(["s:api:read"]),
            trustedIssuer: (Identity, new RsaSecurityKey(rsa)));
        var advice = new AdviceContext(sp);

        var machineResult = await handler.HandleAsync(
            CreateRequest(MintWithSubject(rsa, "test-client"), scope: "api:read"),
            null, null, advice, CancellationToken.None);
        var machineGrant = AuthorizationGrantContexts.Deserialize(
            machineResult.Properties![Properties.GrantContext]);
        Assert.Equal(GrantSubjectKinds.Application, machineGrant!.SubjectKind);

        var userResult = await handler.HandleAsync(
            CreateRequest(MintWithSubject(rsa, "users/u-1"), scope: "api:read"),
            null, null, advice, CancellationToken.None);
        var userGrant = AuthorizationGrantContexts.Deserialize(
            userResult.Properties![Properties.GrantContext]);
        Assert.Equal(GrantSubjectKinds.EndUser, userGrant!.SubjectKind);

        var custom = new Mock<IGrantSubjectClassifier>();
        custom.Setup(c => c.Classify(GrantTypes.JwtBearer, "users/u-1", "test-client", It.IsAny<ClaimsPrincipal?>()))
              .Returns(GrantSubjectKinds.Application);
        var (customHandler, customSp, _) = CreateHandler(
            application: CreateApplication(["s:api:read"]),
            trustedIssuer: (Identity, new RsaSecurityKey(rsa)),
            classifier: custom.Object);
        var overridden = await customHandler.HandleAsync(
            CreateRequest(MintWithSubject(rsa, "users/u-1"), scope: "api:read"),
            null, null, new AdviceContext(customSp), CancellationToken.None);
        var overriddenGrant = AuthorizationGrantContexts.Deserialize(
            overridden.Properties![Properties.GrantContext]);
        Assert.Equal(GrantSubjectKinds.Application, overriddenGrant!.SubjectKind);
    }

    private static SchemataApplication CreateApplication(IReadOnlyList<string> scopes) {
        var app = new SchemataApplication {
            Uid        = Guid.NewGuid(),
            ClientId   = "test-client",
            GrantTypes = [GrantTypes.JwtBearer],
            Permissions = ["e:/Connect/Token"],
        };
        if (scopes.Count > 0) {
            app.Scope = string.Join(' ', scopes.Select(x => x.StartsWith("s:", StringComparison.Ordinal) ? x[2..] : x));
        }

        return app;
    }

    private static (JwtBearerGrantHandler<SchemataApplication, SchemataToken> handler,
        IServiceProvider sp,
        Mock<IApplicationManager<SchemataApplication>> manager) CreateHandler(
            SchemataApplication?                   application   = null,
            (string? Issuer, SecurityKey? Key)     trustedIssuer = default,
            Mock<ITokenStore<SchemataToken>>?      slots         = null,
            IGrantSubjectClassifier?               classifier    = null
        ) {
        application ??= CreateApplication(["s:api:read"]);

        var clientAuth = new Mock<IClientAuthenticationService<SchemataApplication>>(MockBehavior.Strict);
        clientAuth.Setup(c => c.AuthenticateAsync(It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                                  It.IsAny<CancellationToken>(),
                                                  It.IsAny<string?>()))
                  .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> { Application = application, Method = ClientAuthMethods.ClientSecretPost, Authenticated = true });

        var manager = new Mock<IApplicationManager<SchemataApplication>>(MockBehavior.Strict);
        manager.SetupTypedMetadata();

        foreach (var perm in application.Permissions!) {
            manager.Setup(m => m.HasPermissionAsync(application, perm, It.IsAny<CancellationToken>()))
                   .ReturnsAsync(true);
        }

        if (slots is null) {
            slots = new();
            slots.Setup(
                     value => value.GetOrCreateAsync(
                         It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                         It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string? parent, string provider, string name, string? marker, TimeSpan _, CancellationToken _) =>
                    new() { Parent = parent, Provider = provider, Key = name, Value = marker });
        }

        var options = new SchemataAuthorizationOptions { Issuer = Issuer };
        if (trustedIssuer.Issuer is not null && trustedIssuer.Key is not null) {
            options.JwtBearerTrustedIssuers[trustedIssuer.Issuer] = trustedIssuer.Key;
        }

        var services = new ServiceCollection();
        services.AddSingleton(manager.Object);
        services.TryAddEnumerable(ServiceDescriptor
                                     .Scoped<ITokenRequestAdvisor<SchemataApplication>,
                                          AdviceRequestGrantPermission<SchemataApplication>>());
        services.TryAddEnumerable(ServiceDescriptor
                                     .Scoped<ITokenRequestAdvisor<SchemataApplication>,
                                          AdviceRequestScopeValidation<SchemataApplication>>());
        var sp = services.BuildServiceProvider();

        var handler = new JwtBearerGrantHandler<SchemataApplication, SchemataToken>(
            clientAuth.Object,
            new(slots.Object, Options.Create(options), new FakeTimeProvider(Now)),
            new(),
            Options.Create(options),
            classifier);
        return (handler, sp, manager);
    }

    private static TokenRequest CreateRequest(string? assertion, string? scope = null) {
        return new() {
            ClientId  = "test-client",
            GrantType = GrantTypes.JwtBearer,
            Assertion = assertion,
            Scope     = scope,
        };
    }

    private static string Mint(RSA key, string? jti = null) {
        var descriptor = new SecurityTokenDescriptor {
            Issuer = Identity,
            Claims = new Dictionary<string, object> {
                ["sub"] = Subject,
                ["aud"] = new[] { Issuer },
                ["jti"] = jti ?? Guid.NewGuid().ToString("n"),
            },
            Expires            = Now.AddMinutes(5).UtcDateTime,
            NotBefore          = Now.AddMinutes(-1).UtcDateTime,
            IssuedAt           = Now.AddMinutes(-1).UtcDateTime,
            SigningCredentials = new(new RsaSecurityKey(key), SecurityAlgorithms.RsaSha256),
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    private static string MintWithSubject(RSA key, string subject) {
        var descriptor = new SecurityTokenDescriptor {
            Issuer = Identity,
            Claims = new Dictionary<string, object> {
                ["sub"] = subject,
                ["aud"] = new[] { Issuer },
                ["jti"] = Guid.NewGuid().ToString("n"),
            },
            Expires            = Now.AddMinutes(5).UtcDateTime,
            NotBefore          = Now.AddMinutes(-1).UtcDateTime,
            IssuedAt           = Now.AddMinutes(-1).UtcDateTime,
            SigningCredentials = new(new RsaSecurityKey(key), SecurityAlgorithms.RsaSha256),
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }
}
