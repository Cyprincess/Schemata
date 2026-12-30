using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Component")]
public class NativeSsoFlowShould
{
    private const string Issuer = "https://localhost";
    private const string Subject = "users/native-user";
    private const string Source = "native-source";
    private const string Target = "native-target";
    private const string Scope = "openid device_sso offline_access";
    private const string Salt = "native-regression-sector-salt";

    [Theory]
    [InlineData(TokenFormats.Reference)]
    [InlineData(TokenFormats.Jwt)]
    [InlineData(TokenFormats.Jwe)]
    public async Task Exchange_Through_The_Canonical_Issuer_Produces_A_Usable_Bound_Token(string format) {
        using var factory = NewFactory(format);
        using var client = factory.CreateClient();
        await SeedClients(factory);
        var source = await IssueSource(factory, client);
        var response = await Exchange(client, source);
        var access = response.GetProperty("access_token").GetString()!;

        Assert.Equal(Schemes.Bearer, response.GetProperty("token_type").GetString());
        Assert.Equal(TokenTypeUris.AccessToken, response.GetProperty("issued_token_type").GetString());
        Assert.Equal("openid", response.GetProperty("scope").GetString());
        var id = new JsonWebToken(response.GetProperty("id_token").GetString()!);
        Assert.Equal(new[] { Target }, id.Audiences);
        Assert.Equal(Subject, id.Subject);
        Assert.False(response.TryGetProperty("device_secret", out _));
        Assert.Equal(format == TokenFormats.Reference ? 0 : format == TokenFormats.Jwt ? 2 : 4,
            access.Count(character => character == '.'));

        var introspection = await Introspect(client, access);
        Assert.True(introspection.GetProperty("active").GetBoolean());
        Assert.Equal(Subject, introspection.GetProperty("sub").GetString());
        Assert.Equal(Target, introspection.GetProperty("client_id").GetString());
        Assert.Equal("openid", introspection.GetProperty("scope").GetString());
        Assert.Equal(new[] { Issuer }, introspection.GetProperty("aud").EnumerateArray().Select(item => item.GetString()));
        using var bearer = new HttpRequestMessage(HttpMethod.Get, Endpoints.Profile);
        bearer.Headers.Authorization = new(Schemes.Bearer, access);
        var profile = await client.SendAsync(bearer);
        Assert.Equal(HttpStatusCode.OK, profile.StatusCode);
        var body = await Read(profile);
        Assert.Equal(Subject, body.GetProperty("sub").GetString());

        using var scope = factory.Services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
        var sid = SidOf(source);
        var rows = new List<SchemataToken>();
        await foreach (var token in tokens.ListBySessionAsync(sid)) {
            if (token.Application == "applications/resource-" + Target && token.Type == TokenTypes.AccessToken) rows.Add(token);
        }
        var persisted = Assert.Single(rows);
        Assert.Equal(Subject, persisted.Parent);
        Assert.Equal(format, persisted.Format);
        if (format == TokenFormats.Reference) {
            Assert.Equal(access, persisted.ReferenceId);
            Assert.False(string.IsNullOrWhiteSpace(persisted.Payload));
        }
    }

    [Fact]
    public async Task Project_The_Canonical_Subject_Into_The_Target_Sector_And_Preserve_Storage_Ownership() {
        using var factory = NewFactory(TokenFormats.Reference);
        using var client = factory.CreateClient();
        await SeedClients(factory, pairwise: true);
        var source = await IssueSource(factory, client);
        var sourceSubject = new JsonWebToken(source.GetProperty("id_token").GetString()!).Subject;
        Assert.False(string.IsNullOrWhiteSpace(sourceSubject));
        Assert.NotEqual(Subject, sourceSubject);

        var issued = await Exchange(client, source);
        var access = issued.GetProperty("access_token").GetString()!;
        var introspection = await Introspect(client, access);
        Assert.True(introspection.GetProperty("active").GetBoolean());
        var targetSubject = introspection.GetProperty("sub").GetString();
        Assert.False(string.IsNullOrWhiteSpace(targetSubject));
        Assert.NotEqual(Subject, targetSubject);
        Assert.NotEqual(sourceSubject, targetSubject);
        var id = new JsonWebToken(issued.GetProperty("id_token").GetString()!);
        Assert.Equal(new[] { Target }, id.Audiences);
        Assert.Equal(targetSubject, id.Subject);
        using var scope = factory.Services.CreateScope();
        var token = await scope.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>()
                               .FindByReferenceIdAsync(access);
        Assert.NotNull(token);
        Assert.Equal(Subject, token.Parent);
        Assert.Equal("applications/resource-" + Target, token.Application);
        Assert.Equal(SidOf(source), token.SessionId);
        var translator = scope.ServiceProvider.GetRequiredService<IPairwiseSubjectTranslator>();
        var sourceCaller = new ClaimsPrincipal(new ClaimsIdentity([new(Claims.ClientId, Source)], "test"));
        var targetCaller = new ClaimsPrincipal(new ClaimsIdentity([new(Claims.ClientId, Target)], "test"));
        Assert.Equal(Subject, await translator.ToCanonicalAsync(sourceSubject, sourceCaller));
        Assert.Equal(Subject, await translator.ToCanonicalAsync(targetSubject, targetCaller));
        Assert.Null(await translator.ToCanonicalAsync(sourceSubject, targetCaller));
        var repeated = await Exchange(client, source);
        var repeatedId = new JsonWebToken(repeated.GetProperty("id_token").GetString()!);
        Assert.Equal(targetSubject, repeatedId.Subject);
        var repeatedIntrospection = await Introspect(client, repeated.GetProperty("access_token").GetString()!);
        Assert.Equal(targetSubject, repeatedIntrospection.GetProperty("sub").GetString());
    }

    [Fact]
    public async Task Issue_In_The_New_Sector_And_Keep_Old_Tokens_Bound_To_Their_Issued_Subject() {
        using var factory = NewFactory(TokenFormats.Reference);
        using var client = factory.CreateClient();
        await SeedClients(factory, pairwise: true);
        var source = await IssueSource(factory, client);
        var before = await Exchange(client, source);
        var beforeSubject = new JsonWebToken(before.GetProperty("id_token").GetString()!).Subject;
        var repeated = await Exchange(client, source);
        Assert.Equal(beforeSubject, new JsonWebToken(repeated.GetProperty("id_token").GetString()!).Subject);

        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var apps = services.GetRequiredService<IApplicationManager<SchemataApplication>>();
        var app = await apps.FindByClientIdAsync(Target);
        Assert.NotNull(app);
        app.SectorIdentifierUri = "https://replacement.example/sector.json";
        await apps.UpdateAsync(app);
        var sourceApp = await apps.FindByClientIdAsync(Source);
        Assert.NotNull(sourceApp);
        sourceApp.SectorIdentifierUri = "https://replacement-source.example/sector.json";
        await apps.UpdateAsync(sourceApp);

        var after = await Exchange(client, source);
        var afterSubject = new JsonWebToken(after.GetProperty("id_token").GetString()!).Subject;
        Assert.NotEqual(Subject, afterSubject);
        Assert.NotEqual(beforeSubject, afterSubject);

        var translator = services.GetRequiredService<IPairwiseSubjectTranslator>();
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new(Claims.ClientId, Target)], "test"));
        Assert.Equal(Subject, await translator.ToCanonicalAsync(beforeSubject, caller));
        Assert.Equal(Subject, await translator.ToCanonicalAsync(afterSubject, caller));

        foreach (var (token, subject) in new[] { (before, beforeSubject), (after, afterSubject) }) {
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoints.Profile);
            request.Headers.Authorization = new(Schemes.Bearer, token.GetProperty("access_token").GetString());
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(subject, (await Read(response)).GetProperty("sub").GetString());
        }
    }

    [Fact]
    public async Task Preserve_External_Audiences_In_Local_Exchange_And_Deny_The_Issuer_Resource() {
        using var factory = NewFactory(TokenFormats.Reference);
        using var client = factory.CreateClient();
        await SeedClients(factory);
        var source = await IssueSource(factory, client);
        var resources = new[] { "https://calendar.example/api", "https://contacts.example/api" };
        var issued = await Exchange(client, source, resources);
        var access = issued.GetProperty("access_token").GetString()!;
        var introspection = await Introspect(client, access);
        Assert.True(introspection.GetProperty("active").GetBoolean());
        Assert.Equal(resources, introspection.GetProperty("aud").EnumerateArray().Select(item => item.GetString()));
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoints.Profile);
        request.Headers.Authorization = new(Schemes.Bearer, access);
        var denied = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Contains("invalid_token", denied.Headers.WwwAuthenticate.ToString());
    }

    [Fact]
    public async Task Apply_Extension_Claim_Destinations_To_The_Exchanged_Token() {
        using var factory = NewFactory(TokenFormats.Jwt, extension: true);
        using var client = factory.CreateClient();
        await SeedClients(factory);
        var source = await IssueSource(factory, client);
        var issued = await Exchange(client, source);
        var jwt = new JsonWebToken(issued.GetProperty("access_token").GetString()!);
        Assert.Equal("native-tenant", jwt.GetClaim("tenant").Value);
        Assert.False(jwt.TryGetClaim("private-note", out _));
        Assert.True((await Introspect(client, jwt.EncodedToken)).GetProperty("active").GetBoolean());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_Reuses_The_Code_Issued_Secret_Without_Another_Record(bool supplySecret) {
        using var factory = NewFactory(TokenFormats.Reference);
        using var client = factory.CreateClient();
        await SeedClients(factory);
        var source = await IssueSource(factory, client);
        var secret = source.GetProperty("device_secret").GetString()!;
        using (var scope = factory.Services.CreateScope()) {
            var token = await scope.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>()
                                   .FindByReferenceIdAsync(secret);
            Assert.NotNull(token);
            Assert.Null(token.Parent);
            Assert.Equal("applications/resource-" + Source, token.Application);
            Assert.Equal(SidOf(source), token.SessionId);
        }
        var before = await SecretCount(factory);
        var refreshed = await Refresh(client, source, supplySecret ? secret : null);
        Assert.Equal(secret, refreshed.GetProperty("device_secret").GetString());
        AssertDeviceSecretBinding(refreshed);
        Assert.Equal(before, await SecretCount(factory));
        Assert.True((await Introspect(client, refreshed.GetProperty("access_token").GetString()!))
            .GetProperty("active").GetBoolean());
    }

    [Fact]
    public async Task Logout_Invalidates_Online_Exchange_And_Refresh_But_Preserves_Offline_Authority() {
        const string onlineScope = "openid device_sso";
        using var factory = NewFactory(TokenFormats.Reference);
        using var client = factory.CreateClient();
        await SeedClients(factory);
        var online = await IssueSource(factory, client, onlineScope);
        var offline = await IssueSource(factory, client);
        var sid = SidOf(online);
        Assert.NotEqual(sid, SidOf(offline));
        var exchanged = await Exchange(client, online);

        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var tokens = services.GetRequiredService<ITokenStore<SchemataToken>>();
        var row = await tokens.FindByReferenceIdAsync(exchanged.GetProperty("access_token").GetString());
        Assert.NotNull(row);
        var family = row.Family;
        Assert.NotNull(family);

        // The ordinary online code exchange issues no refresh token. Seed an issuance with the
        // target exchange's established family and its inherited online session dependency.
        var signIn = services.GetRequiredService<IAuthorizationSignInService>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new(IdentityClaims.Subject, Subject), new(Claims.ClientId, Target),
        ], "test"));
        var dependent = await signIn.IssueAsync(principal, new Dictionary<string, string?> {
            [Properties.GrantType] = GrantTypes.RefreshToken,
            [Properties.GrantContext] = row.GrantContext,
            [Properties.Scope] = Scopes.OpenId,
            [Properties.SessionId] = sid,
        }, AuthorizationSignInResponseKind.Token);
        var refresh = dependent.Token?.RefreshToken;
        Assert.NotNull(refresh);
        var rotated = (await Token(client, RefreshFields(refresh))).GetProperty("refresh_token").GetString();
        Assert.NotNull(rotated);
        Assert.NotEqual(refresh, rotated);

        await services.GetRequiredService<IOpLogoutService>().LogoutAsync(
            null, Subject, sid, new Schemata.Abstractions.Advisors.AdviceContext(services));

        Assert.True(await tokens.IsFamilyActiveAsync(family));
        await AssertInvalidGrant(client, ExchangeFields(online, []));
        await AssertInvalidGrant(client, RefreshFields(rotated));
        await Exchange(client, offline);
        Assert.NotEqual(offline.GetProperty("refresh_token").GetString(),
            (await Refresh(client, offline)).GetProperty("refresh_token").GetString());

        static List<KeyValuePair<string, string>> RefreshFields(string token) => [
            new("grant_type", GrantTypes.RefreshToken), new("client_id", Target),
            new("client_secret", "native-secret"), new("refresh_token", token),
        ];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Narrowed_Code_Exchange_Cannot_Publish_An_Offline_Secret_Without_Refresh(bool supplySecret) {
        using var factory = NewFactory(TokenFormats.Reference);
        using var client = factory.CreateClient();
        await SeedClients(factory);
        var original = await IssueSource(factory, client);
        await Exchange(client, original);
        var before = await SecretCount(factory);

        var code = await IssueCode(factory, Scope, SidOf(original));
        var fields = CodeFields(code);
        fields.Add(new("scope", "openid device_sso"));
        if (supplySecret) {
            fields.Add(new("device_secret", original.GetProperty("device_secret").GetString()!));
        }
        await AssertInvalidGrant(client, fields);

        Assert.Equal(before, await SecretCount(factory));
        var refreshed = await Refresh(client, original, original.GetProperty("device_secret").GetString());
        Assert.Equal(original.GetProperty("device_secret").GetString(), refreshed.GetProperty("device_secret").GetString());
        await Exchange(client, refreshed);
    }

    [Fact]
    public async Task Device_Secret_Expiry_Ends_Exchange_Without_Revoking_Its_Offline_Family() {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var factory = NewFactory(TokenFormats.Reference, clock: clock).WithServices(services =>
            services.Configure<NativeSingleSignOnOptions>(options => options.DeviceSecretLifetime = TimeSpan.FromMinutes(1)));
        using var client = factory.CreateClient();
        await SeedClients(factory);
        var source = await IssueSource(factory, client);
        await Exchange(client, source);

        clock.Advance(TimeSpan.FromMinutes(1));
        await AssertInvalidGrant(client, ExchangeFields(source, []));
        var refreshed = await Refresh(client, source);
        Assert.NotEqual(source.GetProperty("device_secret").GetString(), refreshed.GetProperty("device_secret").GetString());
        await Exchange(client, refreshed);
    }

    [Fact]
    public async Task Publish_The_Device_Secret_With_The_Configured_Lifetime() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 9, 12, 0, 0, TimeSpan.Zero));
        using var factory = NewFactory(TokenFormats.Reference, clock: clock).WithEnvironment("NativeLongSecret");
        using var client = factory.CreateClient();
        await SeedClients(factory);

        var response = await IssueSource(factory, client);

        using var scope = factory.Services.CreateScope();
        var tokens = scope.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
        var stored = await tokens.FindByReferenceIdAsync(response.GetProperty("device_secret").GetString());
        Assert.NotNull(stored);
        Assert.Equal(TokenTypes.DeviceSecret, stored.Type);
        Assert.Equal(new DateTime(2026, 10, 9, 12, 0, 0, DateTimeKind.Utc), stored.ExpireTime);
    }

    private static async Task AssertInvalidGrant(HttpClient client, List<KeyValuePair<string, string>> fields) {
        using var response = await client.PostAsync(Endpoints.Token, new FormUrlEncodedContent(fields));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(OAuthErrors.InvalidGrant, (await Read(response)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Revoke_Refresh_Family_Without_Revoking_Independent_Grant() {
        using var factory = NewFactory(TokenFormats.Reference).WithEnvironment("Revocation");
        using var client = factory.CreateClient();
        await SeedClients(factory);
        var revoked = await IssueSource(factory, client);
        var independent = await IssueSource(factory, client);
        using (var scope = factory.Services.CreateScope()) {
            var apps = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
            var app = (await apps.FindByClientIdAsync(Source))!;
            app.Permissions!.Add("e:/Connect/Revoke");
            await apps.UpdateAsync(app);
        }
        using var response = await client.PostAsync("/Connect/Revoke", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["client_id"] = Source, ["client_secret"] = "native-secret",
            ["token"] = revoked.GetProperty("refresh_token").GetString()!,
        }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False((await Introspect(client, revoked.GetProperty("access_token").GetString()!)).GetProperty("active").GetBoolean());
        Assert.True((await Introspect(client, independent.GetProperty("access_token").GetString()!)).GetProperty("active").GetBoolean());
        using var rejected = await client.PostAsync("/Connect/Token", new FormUrlEncodedContent(new Dictionary<string, string> {
            ["grant_type"] = GrantTypes.RefreshToken, ["client_id"] = Source, ["client_secret"] = "native-secret",
            ["refresh_token"] = revoked.GetProperty("refresh_token").GetString()!,
        }));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var error = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Equal(OAuthErrors.InvalidGrant, error.RootElement.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("client")]
    [InlineData("session")]
    [InlineData("device")]
    [InlineData("expired")]
    [InlineData("revoked")]
    public async Task Refresh_Does_Not_Reuse_A_Secret_Outside_Its_Live_Binding(string mismatch) {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var factory = NewFactory(TokenFormats.Reference, clock: clock);
        using var client = factory.CreateClient();
        await SeedClients(factory);
        var source = await IssueSource(factory, client);
        var secret = source.GetProperty("device_secret").GetString()!;
        using (var scope = factory.Services.CreateScope()) {
            var tokens = scope.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>();
            var token = await tokens.FindByReferenceIdAsync(secret);
            Assert.NotNull(token);
            switch (mismatch) {
                case "client": token.Application = "applications/resource-" + Target; break;
                case "session": token.SessionId = "other-session"; break;
                case "device": token.DeviceId = "other-device"; break;
                case "expired": token.ExpireTime = clock.GetUtcNow().UtcDateTime; break;
                case "revoked": token.Status = TokenStatuses.Revoked; break;
            }
            await tokens.UpdateAsync(token);
        }
        var before = await SecretCount(factory);
        var refreshed = await Refresh(client, source);
        var replacement = refreshed.GetProperty("device_secret").GetString()!;
        Assert.NotEqual(secret, replacement);
        AssertDeviceSecretBinding(refreshed);
        Assert.Equal(before + 1, await SecretCount(factory));
        using var verify = factory.Services.CreateScope();
        var created = await verify.ServiceProvider.GetRequiredService<ITokenStore<SchemataToken>>()
                                  .FindByReferenceIdAsync(replacement);
        Assert.NotNull(created);
        Assert.Equal("applications/resource-" + Source, created.Application);
        Assert.Equal(SidOf(source), created.SessionId);
        Assert.Equal("native-device", created.DeviceId);
    }

    private static WebAppFactory NewFactory(string format, bool extension = false, FakeTimeProvider? clock = null) {
        return new WebAppFactory().WithEnvironment("Native").WithServices(services => {
            services.PostConfigure<SchemataAuthorizationOptions>(options => {
                options.AccessTokenFormat = format;
                options.PairwiseSalt = Salt;
            });
            services.AddSingleton<TimeProvider>(clock ?? new FakeTimeProvider(DateTimeOffset.UtcNow));
            services.AddSingleton<IDeviceIdResolver, NativeDeviceResolver>();
            if (extension) {
                services.AddSingleton<IClaimsAdvisor, TenantClaims>();
                services.AddSingleton<IDestinationAdvisor, TenantDestination>();
            }
        });
    }

    private static async Task SeedClients(WebAppFactory factory, bool pairwise = false) {
        using var scope = factory.Services.CreateScope();
        var apps = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
        var securities = scope.ServiceProvider.GetRequiredService<ISecurityStore<SchemataSecurity>>();
        var verifier = scope.ServiceProvider.GetRequiredService<ISecretVerifier>();
        foreach (var clientId in new[] { Source, Target }) {
            var app = new SchemataApplication {
                Name = "resource-" + clientId,
                ClientId = clientId,
                TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretPost,
                RedirectUris = [Issuer + "/callback"],
                SubjectType = pairwise ? SubjectTypes.Pairwise : SubjectTypes.Public,
                SectorIdentifierUri = "https://" + (clientId == Source ? "source" : "target") + ".example/sector.json",
Permissions = ["e:/Connect/Token"],
                GrantTypes = ["authorization_code", "refresh_token", GrantTypes.TokenExchange],
                ResponseTypes = ["code"],
                Scope = "openid device_sso offline_access",
            };
            await apps.CreateAsync(app);
            await scope.ServiceProvider.GetRequiredService<IAuthorizationManager<SchemataAuthorization>>().CreateAsync(new() {
                Name = "consent-" + clientId, Application = app.CanonicalName, Subject = Subject,
                Type = AuthorizationTypes.Permanent, Status = TokenStatuses.Valid, Scopes = app.Scope,
            });
            var row = new SchemataSecurity {
                Parent = SecurityParents.Application(app),
                Key = clientId,
                Kind = SecurityConstants.Kinds.Password,
                Usage = SecurityConstants.Usages.Authentication,
                Algorithm = SecurityConstants.Algorithms.Pbkdf2,
                Status = SecurityConstants.Statuses.Valid,
            };
            row.Value = await verifier.HashAsync(row, "native-secret");
            await securities.CreateAsync(row);
        }
    }

    private static async Task<JsonElement> IssueSource(WebAppFactory factory, HttpClient client, string requestedScope = Scope) {
        var source = await Token(client, CodeFields(await IssueCode(factory, requestedScope)));
        AssertDeviceSecretBinding(source);
        return source;
    }

    private static List<KeyValuePair<string, string>> CodeFields(string code) => [
        new("grant_type", GrantTypes.AuthorizationCode), new("client_id", Source),
        new("client_secret", "native-secret"), new("redirect_uri", Issuer + "/callback"), new("code", code),
    ];

    private static async Task<string> IssueCode(WebAppFactory factory, string requestedScope, string? sid = null) {
        using var scope = factory.Services.CreateScope();
        var signIn = scope.ServiceProvider.GetRequiredService<IAuthorizationSignInService>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new(IdentityClaims.Subject, Subject), new(Claims.ClientId, Source),
        ], "test"));
        var code = await signIn.IssueAsync(principal, new Dictionary<string, string?> {
            [Properties.GrantType] = GrantTypes.AuthorizationCode,
            [Properties.ResponseType] = ResponseTypes.Code,
            [Properties.Scope] = requestedScope,
            [Properties.RedirectUri] = Issuer + "/callback",
            [Properties.ResponseMode] = ResponseModes.Query,
            [Properties.GrantProfile] = GrantProfiles.OpenIdConnect,
            [Properties.SessionId] = sid,
        }, AuthorizationSignInResponseKind.Callback);
        Assert.NotNull(code.Callback);
        return code.Callback.Parameters[Parameters.Code]!;
    }

    private static void AssertDeviceSecretBinding(JsonElement response) {
        var secret = response.GetProperty("device_secret").GetString()!;
        var id = new JsonWebToken(response.GetProperty("id_token").GetString()!);
        Assert.Equal(SigningAlgorithms.RsaSha256, id.Alg);
        var digest = SHA256.HashData(Encoding.ASCII.GetBytes(secret));
        Assert.Equal(Base64UrlEncoder.Encode(digest.AsSpan(0, digest.Length / 2).ToArray()),
            id.GetClaim(Claims.DsHash).Value);
        Assert.False(string.IsNullOrWhiteSpace(id.GetClaim(Claims.SessionId).Value));
        Assert.Equal(new[] { Source }, id.Audiences);
    }

    private static string SidOf(JsonElement response) {
        var sid = new JsonWebToken(response.GetProperty("id_token").GetString()!).GetClaim(Claims.SessionId).Value;
        Assert.False(string.IsNullOrWhiteSpace(sid));
        return sid;
    }

    private static Task<JsonElement> Exchange(HttpClient client, JsonElement source, params string[] resources) =>
        Token(client, ExchangeFields(source, resources));

    private static List<KeyValuePair<string, string>> ExchangeFields(JsonElement source, string[] resources) {
        var fields = new List<KeyValuePair<string, string>> {
            new("grant_type", GrantTypes.TokenExchange), new("client_id", Target),
            new("client_secret", "native-secret"), new("subject_token", source.GetProperty("id_token").GetString()!),
            new("subject_token_type", TokenTypeUris.IdToken),
            new("actor_token", source.GetProperty("device_secret").GetString()!),
            new("actor_token_type", TokenTypeUris.DeviceSecret),
            new("requested_token_type", TokenTypeUris.AccessToken), new("audience", Issuer), new("scope", "openid"),
        };
        fields.AddRange(resources.Select(resource => new KeyValuePair<string, string>("resource", resource)));
        return fields;
    }

    private static Task<JsonElement> Refresh(HttpClient client, JsonElement source, string? secret = null) {
        var fields = new List<KeyValuePair<string, string>> {
            new("grant_type", GrantTypes.RefreshToken), new("client_id", Source),
            new("client_secret", "native-secret"), new("refresh_token", source.GetProperty("refresh_token").GetString()!),
        };
        if (secret is not null) fields.Add(new("device_secret", secret));
        return Token(client, fields);
    }

    private static async Task<JsonElement> Token(HttpClient client, List<KeyValuePair<string, string>> fields) {
        using var response = await client.PostAsync(Endpoints.Token, new FormUrlEncodedContent(fields));
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await Read(response);
    }

    private static async Task<JsonElement> Introspect(HttpClient client, string access) {
        using var response = await client.PostAsync("/Connect/Introspect", new FormUrlEncodedContent([
            new("client_id", "introspect-client"), new("client_secret", "introspect-secret"), new("token", access),
        ]));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await Read(response);
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response) {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        return document.RootElement.Clone();
    }

    private static async Task<int> SecretCount(WebAppFactory factory) {
        using var scope = factory.Services.CreateScope();
        var contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>();
        await using var context = await contexts.CreateDbContextAsync();
        return await context.Set<SchemataToken>().CountAsync(token => token.Type == TokenTypes.DeviceSecret);
    }

    private sealed class NativeDeviceResolver : IDeviceIdResolver
    {
        public Task<string?> ResolveAsync(ClaimsPrincipal? principal, string? subject, CancellationToken ct = default) =>
            Task.FromResult<string?>("native-device");
    }

    private sealed class TenantClaims : IClaimsAdvisor
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, List<Claim> claims, AuthorizationClaimContext issuance, CancellationToken ct = default) {
            claims.Add(new("tenant", "native-tenant"));
            claims.Add(new("private-note", "internal"));
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class TenantDestination : IDestinationAdvisor
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, Claim claim, HashSet<string> destinations,
            ClaimsPrincipal principal, AuthorizationClaimContext issuance, CancellationToken ct = default) {
            if (claim.Type == "tenant") destinations.Add(ClaimDestinations.AccessToken);
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
