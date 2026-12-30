using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

using Schemata.Authorization.Tests;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class GrantResourceBindingShould
{
    private const string TestClientId    = "test-client";
    private const string TestRedirectUri = "https://example.com/callback";
    private const string TestCode        = "auth-code";
    private const string ResourceA       = "https://cal.example.com/";
    private const string ResourceB       = "https://contacts.example.com/";
    private const string ResourceC       = "https://foreign.example.com/";

    private static readonly JsonSerializerOptions JsonOptions = new();

    #region AuthorizationCodeHandler consistency

    public sealed class CodeExchange
    {
        private static readonly DateTimeOffset Now = new(2026, 8, 26, 0, 0, 0, TimeSpan.Zero);

        private static (
            AuthorizationCodeHandler<SchemataApplication, SchemataToken> Handler,
            AdviceContext Ctx
        ) Create(AuthorizeRequest payload) {
            var token = new SchemataToken {
                Uid         = Guid.NewGuid(),
                Type        = TokenTypes.AuthorizationCode,
                Status      = TokenStatuses.Valid,
                ExpireTime  = Now.AddMinutes(5).UtcDateTime,
                Parent      = "user-1",
                Application = $"applications/{TestClientId}",
                ReferenceId = TestCode,
                Payload     = JsonSerializer.Serialize(new AuthorizationCodePayload {
                    Request = payload,
                    Grant = new() {
                        Subject     = "user-1",
                        SubjectKind = GrantSubjectKinds.EndUser,
                        Source      = GrantTypes.AuthorizationCode,
                        Scope       = payload.Scope,
                    },
                }, JsonOptions),
            };

            var tokens = new Mock<ITokenStore<SchemataToken>>();
            tokens.Setup(t => t.FindByReferenceIdAsync(TestCode, It.IsAny<CancellationToken>()))
                  .ReturnsAsync(token);
            tokens.Setup(t => t.TryRedeemAsync(token, It.IsAny<CancellationToken>())).ReturnsAsync(true);

            var app = new SchemataApplication {
                Uid           = Guid.NewGuid(),
                ClientId      = TestClientId,
                CanonicalName = $"applications/{TestClientId}",
            };
            var clientAuth = new Mock<IClientAuthenticationService<SchemataApplication>>();
            clientAuth.Setup(c => c.AuthenticateAsync(
                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                  It.IsAny<CancellationToken>(),
                                  It.IsAny<string?>()))
                      .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> { Application = app, Method = ClientAuthMethods.ClientSecretPost, Authenticated = true });

            var services = new ServiceCollection();
            services.AddSingleton(tokens.Object);
            services.AddSingleton<ICodeExchangeAdvisor<SchemataApplication>>(
                new AdviceCodeExchangeValidation<SchemataApplication, SchemataToken>(
                    tokens.Object, new FakeTimeProvider(Now)));
            var sp = services.BuildServiceProvider();

            var handler = new AuthorizationCodeHandler<SchemataApplication, SchemataToken>(
                clientAuth.Object, tokens.Object, Options.Create(JsonOptions),
                Options.Create(new CodeFlowOptions()));

            return (handler, new(sp));
        }

        private static TokenRequest CreateRequest(ICollection<string>? resources = null) {
            return new() {
                GrantType   = GrantTypes.AuthorizationCode,
                Code        = TestCode,
                ClientId    = TestClientId,
                RedirectUri = TestRedirectUri,
                Resource    = resources,
            };
        }

        private static AuthorizeRequest CreatePayload(ICollection<string>? resources = null) {
            return new() {
                ClientId    = TestClientId,
                RedirectUri = TestRedirectUri,
                Scope       = "openid",
                Resource    = resources,
            };
        }

        [Fact]
        public async Task Exchange_With_The_Granted_Set_In_Any_Order_Succeeds() {
            var (handler, ctx) = Create(CreatePayload([ResourceA, ResourceB]));
            var result = await handler.HandleAsync(CreateRequest([ResourceB, ResourceA]), null, null,ctx, 
                CancellationToken.None);

            Assert.Equal(AuthorizationStatus.SignIn, result.Status);
            Assert.Equal($"{ResourceB} {ResourceA}", result.Properties![Properties.Resources]);
        }

        [Fact]
        public async Task Exchange_With_A_Different_Set_Is_InvalidTarget() {
            var (handler, ctx) = Create(CreatePayload([ResourceA, ResourceB]));
            var ex = await Assert.ThrowsAsync<OAuthException>(
                () => handler.HandleAsync(CreateRequest([ResourceA, ResourceC]), null, null, ctx, CancellationToken.None));

            Assert.Equal(OAuthErrors.InvalidTarget, ex.Status);
        }

        [Fact]
        public async Task Exchange_Without_Resources_Adopts_The_Granted_Set() {
            var (handler, ctx) = Create(CreatePayload([ResourceA, ResourceB]));
            var result = await handler.HandleAsync(CreateRequest(), null, null,ctx,  CancellationToken.None);

            Assert.Equal(AuthorizationStatus.SignIn, result.Status);
            Assert.Equal($"{ResourceA} {ResourceB}", result.Properties![Properties.Resources]);
        }

        [Fact]
        public async Task Exchange_With_Resources_When_None_Granted_Is_InvalidTarget() {
            var (handler, ctx) = Create(CreatePayload());
            var ex = await Assert.ThrowsAsync<OAuthException>(
                () => handler.HandleAsync(CreateRequest([ResourceA]), null, null,ctx,  CancellationToken.None));

            Assert.Equal(OAuthErrors.InvalidTarget, ex.Status);
        }
    }

    #endregion

    #region RefreshTokenHandler consistency

    public sealed class Refresh
    {
        private static async Task<(RefreshTokenHandler<SchemataApplication, SchemataSecurity, SchemataToken> Handler, AdviceContext Ctx)>
            Create(string? granted = $"{ResourceA} {ResourceB}") {
            var authOpts = new SchemataAuthorizationOptions { Issuer = "https://auth.example.com" };
            var tokenService = TestSecurityKeys.CreateTokenService(authOpts);

            var claims = new List<Claim> {
                new(IdentityClaims.Subject, "user-1"),
                new(Claims.Scope, "openid offline_access"),
            };
            if (granted is not null) {
                claims.Add(new(Claims.Resources, granted));
            }

            var refreshToken = new SchemataToken {
                Uid         = Guid.NewGuid(),
                Type        = TokenTypes.RefreshToken,
                Status      = TokenStatuses.Valid,
                ReferenceId = "rt-ref",
                Payload     = await tokenService.CreateToken(claims, TimeSpan.FromHours(1)),
                Parent      = "user-1",
                GrantContext = AuthorizationGrantContexts.Serialize(new() {
                    Subject     = "user-1",
                    SubjectKind = GrantSubjectKinds.EndUser,
                    Source      = GrantTypes.AuthorizationCode,
                    Scope       = "openid offline_access",
                }),
            };

            var tokens = new Mock<ITokenStore<SchemataToken>>();
            tokens.Setup(t => t.FindByReferenceIdAsync("rt-ref", It.IsAny<CancellationToken>()))
                  .ReturnsAsync(refreshToken);
            tokens.Setup(t => t.TryRedeemAsync(refreshToken, It.IsAny<CancellationToken>())).ReturnsAsync(true);

            var app = new SchemataApplication { Uid = Guid.NewGuid(), ClientId = "test" };
            var clientAuth = new Mock<IClientAuthenticationService<SchemataApplication>>();
            clientAuth.Setup(c => c.AuthenticateAsync(
                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                  It.IsAny<Dictionary<string, List<string?>>?>(),
                                  It.IsAny<CancellationToken>(),
                                  It.IsAny<string?>()))
                      .ReturnsAsync(new ClientAuthenticationResult<SchemataApplication> { Application = app, Method = ClientAuthMethods.ClientSecretPost, Authenticated = true });

            var sp      = new ServiceCollection().BuildServiceProvider();
            var handler = new RefreshTokenHandler<SchemataApplication, SchemataSecurity, SchemataToken>(
                clientAuth.Object, tokens.Object, tokenService,
                Options.Create(new RefreshTokenFlowOptions()), sp);

            return (handler, new(sp));
        }

        private static TokenRequest CreateRequest(ICollection<string>? resources = null) {
            return new() {
                GrantType    = GrantTypes.RefreshToken,
                ClientId     = "test",
                RefreshToken = "rt-ref",
                Resource     = resources,
            };
        }

        [Fact]
        public async Task Refresh_With_A_Subset_Of_The_Granted_Resources_Succeeds() {
            var (handler, ctx) = await Create();
            var result = await handler.HandleAsync(CreateRequest([ResourceA]), null, null,ctx,  CancellationToken.None);

            Assert.Equal(AuthorizationStatus.SignIn, result.Status);
            Assert.Equal($"{ResourceA} {ResourceB}", result.Properties![Properties.Resources]);
        }

        [Fact]
        public async Task Refresh_With_The_Full_Granted_Set_Succeeds() {
            var (handler, ctx) = await Create();
            var result = await handler.HandleAsync(CreateRequest([ResourceB, ResourceA]), null, null,ctx, 
                CancellationToken.None);

            Assert.Equal(AuthorizationStatus.SignIn, result.Status);
        }

        [Fact]
        public async Task Refresh_With_A_Foreign_Resource_Is_InvalidTarget() {
            var (handler, ctx) = await Create();
            var ex = await Assert.ThrowsAsync<OAuthException>(
                () => handler.HandleAsync(CreateRequest([ResourceC]), null, null,ctx,  CancellationToken.None));

            Assert.Equal(OAuthErrors.InvalidTarget, ex.Status);
        }


        [Fact]
        public async Task Refresh_With_Resources_When_None_Granted_Is_InvalidTarget() {
            var (handler, ctx) = await Create(granted: null);
            var ex = await Assert.ThrowsAsync<OAuthException>(
                () => handler.HandleAsync(CreateRequest([ResourceA]), null, null,ctx,  CancellationToken.None));

            Assert.Equal(OAuthErrors.InvalidTarget, ex.Status);
        }
    }

    #endregion
}
