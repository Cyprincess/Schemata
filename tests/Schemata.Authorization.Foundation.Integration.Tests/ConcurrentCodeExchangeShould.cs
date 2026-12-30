using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Common;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public class ConcurrentCodeExchangeShould
{
    private const string RedirectUri = "https://localhost/callback";
    private const string Challenge   = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
    private const string Verifier    = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";

    [Theory]
    [InlineData("openid")]
    [InlineData("openid offline_access")]
    public async Task Allow_One_Winner_Return_Rfc6749_InvalidGrant_To_Loser_And_Revoke_Winners_Tokens(string scope) {
        var dbPath = Path.Combine(Path.GetTempPath(), $"schemata-concurrent-code-{Guid.NewGuid():N}.db");
        try {
            await using var factory = new WebAppFactory()
                .WithSqliteFile(dbPath)
                .WithAuthenticatedInteraction();
            using var interactive = factory.CreateClient(new() { AllowAutoRedirect = false });
            interactive.DefaultRequestHeaders.Authorization = new(WebAppFactory.InteractionScheme);

            var code = await IssueAuthorizationCodeAsync(interactive, scope);

            var pending = 2;
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<(HttpStatusCode Status, string Body)> ExchangeAsync() {
                using var client = factory.CreateClient();
                using var content = new FormUrlEncodedContent(new Dictionary<string, string> {
                    ["grant_type"]    = GrantTypes.AuthorizationCode,
                    ["client_id"]     = "code-client",
                    ["client_secret"] = "code-secret",
                    ["code"]          = code,
                    ["redirect_uri"]  = RedirectUri,
                    ["code_verifier"] = Verifier,
                });
                if (Interlocked.Decrement(ref pending) == 0) {
                    start.TrySetResult();
                }
                await start.Task;
                using var response = await client.PostAsync("/connect/token", content);
                return (response.StatusCode, await response.Content.ReadAsStringAsync());
            }

            var results = await Task.WhenAll(Task.Run(ExchangeAsync), Task.Run(ExchangeAsync));

            var winners = results.Where(r => r.Status == HttpStatusCode.OK).ToList();
            var losers  = results.Where(r => r.Status == HttpStatusCode.BadRequest).ToList();

            Assert.Single(winners);
            Assert.Single(losers);

            using var winnerJson = JsonDocument.Parse(winners[0].Body);
            var accessToken = winnerJson.RootElement.GetProperty("access_token").GetString();
            Assert.False(string.IsNullOrWhiteSpace(accessToken));

            using var loserJson = JsonDocument.Parse(losers[0].Body);
            Assert.Equal(OAuthErrors.InvalidGrant, loserJson.RootElement.GetProperty("error").GetString());
            Assert.False(loserJson.RootElement.TryGetProperty("code", out _));

            using var scopeProvider = factory.Services.CreateScope();
            var dbFactory = scopeProvider.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync();

            var codeRow = await db.Tokens.SingleAsync(t => t.ReferenceId == code);
            Assert.Equal(TokenStatuses.Revoked, codeRow.Status);
            Assert.False(string.IsNullOrWhiteSpace(codeRow.Authorization));

            var authorizationTokens = await db.Tokens
                .Where(t => t.Authorization == codeRow.Authorization && t.Type != SecurityConstants.TokenTypes.SessionParticipant)
                .ToListAsync();
            Assert.True(authorizationTokens.Count >= 2);
            Assert.All(authorizationTokens, row => Assert.Equal(TokenStatuses.Revoked, row.Status));

            if (scope.Contains(Scopes.OfflineAccess, StringComparison.Ordinal)) {
                var refreshToken = winnerJson.RootElement.GetProperty("refresh_token").GetString();
                var refreshRow = await db.Tokens.SingleAsync(t => t.ReferenceId == refreshToken);
                Assert.Equal(TokenStatuses.Revoked, refreshRow.Status);

                var family = refreshRow.Family;
                Assert.False(string.IsNullOrWhiteSpace(family));

                var tokenStore = scopeProvider.ServiceProvider
                    .GetRequiredService<Schemata.Security.Skeleton.Services.ITokenStore<SchemataToken>>();
                Assert.False(await tokenStore.IsFamilyActiveAsync(family));

                var marker = await db.Tokens.SingleAsync(
                    t => t.FamilyKey == family && t.Type == SecurityConstants.TokenTypes.Family);
                Assert.Equal(SecurityConstants.Statuses.FamilyInvalidated, marker.Status);

                using var refreshClient = factory.CreateClient();
                using var refreshResponse = await refreshClient.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string?> {
                    ["grant_type"]    = GrantTypes.RefreshToken,
                    ["client_id"]     = "code-client",
                    ["client_secret"] = "code-secret",
                    ["refresh_token"] = refreshToken,
                }));
                Assert.Equal(HttpStatusCode.BadRequest, refreshResponse.StatusCode);
                using var refreshError = await JsonDocument.ParseAsync(await refreshResponse.Content.ReadAsStreamAsync());
                Assert.Equal(OAuthErrors.InvalidGrant, refreshError.RootElement.GetProperty("error").GetString());
            }
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) {
                File.Delete(dbPath);
            }
        }
    }


    [Fact]
    public async Task Multi_Token_Non_Family_Retry_Publishes_Atomically_Without_AlreadyExists() {
        var dbPath = Path.Combine(Path.GetTempPath(), $"schemata-multitoken-retry-{Guid.NewGuid():N}.db");
        try {
            var abortOnce = new AbortFirstCodeUpdateAdvisor();
            await using var factory = new WebAppFactory()
                .WithSqliteFile(dbPath)
                .WithServices(services => {
                    services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryUpdateAdvisor<SchemataToken>>(abortOnce));
                });

            string authName;
            string codeRef = "redeemed-multi-" + Guid.NewGuid().ToString("N");
            using (var seedScope = factory.Services.CreateScope()) {
                var dbFactory = seedScope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>();
                await using var db = await dbFactory.CreateDbContextAsync();
                var auth = new SchemataAuthorization {
                    Name = "auth-multi-1",
                    CanonicalName = "authorizations/auth-multi-1",
                    Application = "applications/code-client",
                    Subject = "users/u-1",
                    Status = TokenStatuses.Valid,
                };
                db.Authorizations.Add(auth);
                db.Tokens.Add(new SchemataToken {
                    Name = "code-multi-1",
                    CanonicalName = "tokens/code-multi-1",
                    Type = TokenTypes.AuthorizationCode,
                    Status = TokenStatuses.Redeemed,
                    ReferenceId = codeRef,
                    Authorization = auth.CanonicalName,
                    Application = "applications/code-client",
                    Parent = "users/u-1",
                });
                await db.SaveChangesAsync();
                authName = auth.CanonicalName;
            }

            using (var issueScope = factory.Services.CreateScope()) {
                var signIn = issueScope.ServiceProvider.GetRequiredService<IAuthorizationSignInService>();
                var deviceToken = new PreparedDeviceSecretTransfer(
                    TokenTypes.DeviceSecret,
                    TokenStatuses.Valid,
                    null,
                    "ds-multi-" + Guid.NewGuid().ToString("N"),
                    null,
                    "applications/code-client",
                    authName,
                    "users/u-1",
                    null,
                    null,
                    null);
                var principal = new ClaimsPrincipal(new ClaimsIdentity([
                    new(IdentityClaims.Subject, "users/u-1"),
                    new(Claims.ClientId, "code-client"),
                ], "grant"));
                var response = await signIn.IssueAsync(principal, new Dictionary<string, string?> {
                    [Properties.GrantType] = GrantTypes.AuthorizationCode,
                    [Properties.Scope] = Scopes.OpenId,
                    [Properties.AuthorizationName] = authName,
                    [Properties.AuthorizationCode] = codeRef,
                    [Properties.DeviceSecretToken] = JsonSerializer.Serialize(deviceToken, SchemataJson.Default),
                }, AuthorizationSignInResponseKind.Token);

                Assert.NotNull(response.Token);
                Assert.Equal(2, abortOnce.Attempts);
            }

            using (var verifyScope = factory.Services.CreateScope()) {
                var dbFactory = verifyScope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>();
                await using var db = await dbFactory.CreateDbContextAsync();
                var created = await db.Tokens
                    .Where(t => t.Authorization == authName && t.Type != TokenTypes.AuthorizationCode)
                    .ToListAsync();
                Assert.Equal(2, created.Count);
                Assert.Contains(created, t => t.Type == TokenTypes.AccessToken);
                Assert.Contains(created, t => t.Type == TokenTypes.DeviceSecret);
            }
        } finally {
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) {
                File.Delete(dbPath);
            }
        }
    }


    private sealed class AbortFirstCodeUpdateAdvisor : IRepositoryUpdateAdvisor<SchemataToken>
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext              context,
            IRepository<SchemataToken> repository,
            SchemataToken              entity,
            MutationOptions            options,
            CancellationToken          ct
        ) {
            if (entity.Type == TokenTypes.AuthorizationCode
             && entity.ReferenceId?.StartsWith("redeemed-multi-", StringComparison.Ordinal) == true
             && Interlocked.Increment(ref _attempts) == 1) {
                throw SchemataResourceErrors.Aborted<SchemataToken>(entity.CanonicalName);
            }

            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private static async Task<string> IssueAuthorizationCodeAsync(HttpClient client, string scope) {
        var authorizeUrl = "/connect/authorize?client_id=code-client"
                         + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri)
                         + "&response_type=code&state=s-concurrent"
                         + "&scope=" + Uri.EscapeDataString(scope)
                         + "&code_challenge=" + Challenge
                         + "&code_challenge_method=S256";
        using var authorize = await client.GetAsync(authorizeUrl);
        Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);
        var query = QueryHelpers.ParseQuery(authorize.Headers.Location!.Query);

        using var approve = await client.PostAsync("/connect/interact", new FormUrlEncodedContent(new Dictionary<string, string?> {
            ["code"]      = query[Parameters.Code].ToString(),
            ["code_type"] = query["code_type"].ToString(),
        }));
        Assert.Equal(HttpStatusCode.Found, approve.StatusCode);
        var callback = QueryHelpers.ParseQuery(approve.Headers.Location!.Query);
        return callback[Parameters.Code].ToString();
    }
}
