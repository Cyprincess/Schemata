using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Component")]
public class DPopTokenEndpointShould : IDisposable
{
    private readonly List<RSA> _keys = [];
    private const string Htu         = "https://localhost" + Endpoints.Token;
    private const string RedirectUri = "https://localhost/callback";

    /// <summary>The RFC 7636 Appendix B verifier/challenge pair.</summary>
    private const string Verifier  = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
    private const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";
    private static readonly DateTimeOffset Anchor = new(2026, 8, 26, 0, 0, 0, TimeSpan.Zero);

    private static WebAppFactory CreateFactory(bool remote, bool jwtRefresh = false, bool requireAllClients = true) =>
        new WebAppFactory()
            .WithEnvironment(requireAllClients ? "Dpop" : "DpopOptional")
            .WithServices(services => {
                services.Configure<SchemataAuthorizationOptions>(options => {
                    options.AccessTokenFormat = TokenFormats.Jwt;
                    if (jwtRefresh) {
                        options.RefreshTokenFormat = TokenFormats.Jwt;
                    }
                });
                services.AddSingleton<TimeProvider>(new FakeTimeProvider(Anchor));
            })
            .WithRabbitMq(remote);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Challenge_A_Proof_Less_Nonce_And_Bind_The_Key_Across_The_Round_Trip(bool remote) {
        var factory = CreateFactory(remote);
        await factory.RunAsync(async unusedToken => {
            using var client  = factory.CreateClient();
            var first = await client.SendAsync(Form("test-client", "test-secret", Proof(null).Proof));

            Assert.Equal(HttpStatusCode.BadRequest, first.StatusCode);

            var challenge = JsonDocument.Parse(await first.Content.ReadAsStreamAsync()).RootElement;
            Assert.Equal("use_dpop_nonce", challenge.GetProperty("error").GetString());
            var nonce = Assert.Single(first.Headers.GetValues("DPoP-Nonce"));
            Assert.False(string.IsNullOrWhiteSpace(nonce));

            var (proof, jkt) = Proof(nonce);
            var second = await client.SendAsync(Form("test-client", "test-secret", proof));

            Assert.Equal(HttpStatusCode.OK, second.StatusCode);

            var token = JsonDocument.Parse(await second.Content.ReadAsStreamAsync()).RootElement;
            Assert.Equal("DPoP", token.GetProperty("token_type").GetString());
            var jwt = new JsonWebTokenHandler().ReadJsonWebToken(token.GetProperty("access_token").GetString());
            Assert.True(jwt.TryGetPayloadValue<JsonElement>("cnf", out var cnf));
            Assert.Equal(jkt, cnf.GetProperty("jkt").GetString());

            if (remote) {
                Assert.Contains(factory.Broker!.Requests, f => f.RoutingKey == "authorization.v1.token");
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_A_Replayed_Rsa_Dpop_Proof(bool remote) {
        var factory = CreateFactory(remote);
        await factory.RunAsync(async ct => {
            using var client = factory.CreateClient();
            using var challengeRequest = Form("test-client", "test-secret", Proof(null).Proof);
            using var challenge = await client.SendAsync(challengeRequest, ct);
            Assert.Equal(HttpStatusCode.BadRequest, challenge.StatusCode);
            var nonce = Assert.Single(challenge.Headers.GetValues(Headers.DpopNonce));

            var (proof, _) = Proof(nonce);
            using var request = Form("test-client", "test-secret", proof);
            using var accepted = await client.SendAsync(request, ct);
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

            await Assert_Replay_Rejected(client, proof, ct);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bind_Fresh_Proofs_From_The_Same_Ec_Key_And_Reject_A_Replay(bool remote) {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = new ECDsaSecurityKey(ec) { CryptoProviderFactory = new() { CacheSignatureProviders = false } };
        var parameters = ec.ExportParameters(false);
        var jwk = new Dictionary<string, object> {
            ["kty"] = "EC",
            ["crv"] = "P-256",
            ["x"]   = Base64UrlEncoder.Encode(parameters.Q.X!),
            ["y"]   = Base64UrlEncoder.Encode(parameters.Q.Y!),
        };

        var factory = CreateFactory(remote);
        await factory.RunAsync(async unusedToken => {
            using var client = factory.CreateClient();
            var (initial, jkt) = Proof(key, jwk, null, "ES256");
            using var challengeRequest = Form("test-client", "test-secret", initial);
            using var challenge = await client.SendAsync(challengeRequest, unusedToken);
            Assert.Equal(HttpStatusCode.BadRequest, challenge.StatusCode);
            var nonce = Assert.Single(challenge.Headers.GetValues(Headers.DpopNonce));

            var (proof, _) = Proof(key, jwk, nonce, "ES256");
            string[] fresh = [proof, Proof(key, jwk, nonce, "ES256").Proof, Proof(key, jwk, nonce, "ES256").Proof];
            foreach (var value in fresh) {
                using var request = Form("test-client", "test-secret", value);
                using var accepted = await client.SendAsync(request, unusedToken);
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

                using var token = JsonDocument.Parse(await accepted.Content.ReadAsStreamAsync(unusedToken));
                Assert.Equal(Schemes.Dpop, token.RootElement.GetProperty("token_type").GetString());
                var jwt = new JsonWebTokenHandler().ReadJsonWebToken(token.RootElement.GetProperty("access_token").GetString());
                Assert.True(jwt.TryGetPayloadValue<JsonElement>(Claims.Cnf, out var cnf));
                Assert.Equal(jkt, cnf.GetProperty(Claims.Jkt).GetString());
            }

            await Assert_Replay_Rejected(client, proof, unusedToken);
        });
    }

    private static async Task Assert_Replay_Rejected(HttpClient client, string proof, CancellationToken ct) {
        using var request = Form("test-client", "test-secret", proof);
        using var response = await client.SendAsync(request, ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
        Assert.Equal(OAuthErrors.InvalidDpopProof, error.RootElement.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Reject_A_Proof_Less_Request_From_A_Bound_Client(bool remote, bool requireAllClients) {
        var factory = CreateFactory(remote, requireAllClients: requireAllClients);
        await factory.RunAsync(async ct => {
            using var client = factory.CreateClient();
            using var bound = Form("dpop-client", "dpop-secret", null);
            using var rejected = await client.SendAsync(bound, ct);
            await Assert_Token_Error(rejected, OAuthErrors.InvalidRequest, ct);

            using var unbound = Form("test-client", "test-secret", null);
            using var response = await client.SendAsync(unbound, ct);
            if (requireAllClients) {
                await Assert_Token_Error(response, OAuthErrors.InvalidRequest, ct);
            } else {
                await Assert_Bearer_Token(response, ct);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_A_Request_Carrying_Two_Dpop_Header_Values(bool remote) {
        var factory = CreateFactory(remote);
        await factory.RunAsync(async unusedToken => {
            using var client  = factory.CreateClient();

            // The proof alone is well formed and reaches the nonce step.
            var (valid, _) = Proof(null);
            var alone      = await client.SendAsync(Form("test-client", "test-secret", valid));

            Assert.Equal(HttpStatusCode.BadRequest, alone.StatusCode);
            var challenge = JsonDocument.Parse(await alone.Content.ReadAsStreamAsync()).RootElement;
            Assert.Equal(OAuthErrors.UseDpopNonce, challenge.GetProperty("error").GetString());

            // RFC 9449 §4.3 step 1: a second field value makes the header ambiguous.
            var (proof, _) = Proof(null);
            using var ambiguous = Form("test-client", "test-secret", null);
            Assert.True(ambiguous.Headers.TryAddWithoutValidation("DPoP", new[] { proof, "garbage" }));

            var response = await client.SendAsync(ambiguous);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
            Assert.Equal("invalid_dpop_proof", error.GetProperty("error").GetString());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Treat_A_Lowercase_Dpop_Field_Name_As_The_Proof_Header(bool remote) {
        var factory = CreateFactory(remote);
        await factory.RunAsync(async unusedToken => {
            using var client  = factory.CreateClient();
            var (proof, _) = Proof(null);

            using var request = Form("test-client", "test-secret", null);
            Assert.True(request.Headers.TryAddWithoutValidation("dpop", proof));

            var response = await client.SendAsync(request);

            // HTTP field names are case-insensitive: the lowercase spelling reaches the nonce step,
            // the same outcome as the canonical DPoP field name.
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
            Assert.Equal(OAuthErrors.UseDpopNonce, error.GetProperty("error").GetString());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bind_The_Access_Token_To_The_Key_Committed_At_Authorize(bool remote) {
        var factory = CreateFactory(remote);
        await factory.RunAsync(async unusedToken => {
            using var client  = factory.CreateClient();
            var nonce         = await Warm_Nonce(client);
            var (proof, jkt)  = Proof(nonce);
            var code          = await Mint_Code(factory, jkt);

            var response = await client.SendAsync(Exchange(code, proof));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var token = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
            Assert.Equal(Schemes.Dpop, token.GetProperty("token_type").GetString());
            var jwt = new JsonWebTokenHandler().ReadJsonWebToken(token.GetProperty("access_token").GetString());
            Assert.True(jwt.TryGetPayloadValue<JsonElement>(Claims.Cnf, out var cnf));
            Assert.Equal(jkt, cnf.GetProperty(Claims.Jkt).GetString());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_An_Exchange_Proof_From_A_Different_Key(bool remote) {
        var factory = CreateFactory(remote);
        await factory.RunAsync(async unusedToken => {
            using var client  = factory.CreateClient();
            var nonce         = await Warm_Nonce(client);
            var (_, jkt)      = Proof(nonce);
            var code          = await Mint_Code(factory, jkt);
            var (other, _)    = Proof(nonce);

            var response = await client.SendAsync(Exchange(code, other));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

            var error = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
            Assert.Equal(OAuthErrors.InvalidGrant, error.GetProperty("error").GetString());
        });
    }

    [Theory]
    [InlineData(true, OAuthErrors.InvalidRequest)]
    [InlineData(false, OAuthErrors.InvalidGrant)]
    public async Task Reject_An_Exchange_Without_The_Committed_Proof(bool requireAllClients, string expectedError) {
        using var factory = CreateFactory(remote: false, requireAllClients: requireAllClients);
        using var client = factory.CreateClient();
        var nonce = await Warm_Nonce(client);
        var (_, jkt) = Proof(nonce);
        var code = await Mint_Code(factory, jkt);

        using var exchange = Exchange(code, null);
        using var rejected = await client.SendAsync(exchange);
        await Assert_Token_Error(rejected, expectedError);

        if (!requireAllClients) {
            using var unbound = Exchange(await Mint_Code(factory, null), null);
            using var response = await client.SendAsync(unbound);
            await Assert_Bearer_Token(response);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Carry_The_Committed_Key_Binding_Into_The_Refresh_Token(bool remote) {
        var factory = CreateFactory(remote, jwtRefresh: true);
        await factory.RunAsync(async unusedToken => {
            using var client  = factory.CreateClient();
            var pair          = await Mint_Bound_Pair(factory, client);

            var refresh = new JsonWebTokenHandler().ReadJsonWebToken(pair.RefreshToken);

            Assert.True(refresh.TryGetPayloadValue<JsonElement>(Claims.Cnf, out var cnf));
            Assert.Equal(pair.Jkt, cnf.GetProperty(Claims.Jkt).GetString());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refresh_A_Bound_Token_With_A_Proof_From_The_Same_Key(bool remote) {
        var factory = CreateFactory(remote, jwtRefresh: true);
        await factory.RunAsync(async unusedToken => {
            using var client  = factory.CreateClient();
            var pair          = await Mint_Bound_Pair(factory, client);

            var (proof, _) = Proof(pair.Key, pair.Jwk, pair.Nonce);
            var response   = await client.SendAsync(Refresh(pair.RefreshToken, proof));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var token = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
            Assert.Equal(Schemes.Dpop, token.GetProperty("token_type").GetString());
            var jwt = new JsonWebTokenHandler().ReadJsonWebToken(token.GetProperty("access_token").GetString());
            Assert.True(jwt.TryGetPayloadValue<JsonElement>(Claims.Cnf, out var cnf));
            Assert.Equal(pair.Jkt, cnf.GetProperty(Claims.Jkt).GetString());
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_A_Refresh_Proof_From_A_Different_Key(bool remote) {
        var factory = CreateFactory(remote, jwtRefresh: true);
        await factory.RunAsync(async unusedToken => {
            using var client  = factory.CreateClient();
            var pair          = await Mint_Bound_Pair(factory, client);
            var (other, _)    = Proof(pair.Nonce);

            var response = await client.SendAsync(Refresh(pair.RefreshToken, other));

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

            var error = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
            Assert.Equal(OAuthErrors.InvalidDpopProof, error.GetProperty("error").GetString());
        });
    }

    [Theory]
    [InlineData(true, OAuthErrors.InvalidRequest)]
    [InlineData(false, OAuthErrors.InvalidDpopProof)]
    public async Task Reject_A_Proof_Less_Refresh_Of_A_Bound_Token(bool requireAllClients, string expectedError) {
        using var factory = CreateFactory(remote: false, jwtRefresh: true, requireAllClients: requireAllClients);
        using var client = factory.CreateClient();
        var pair = await Mint_Bound_Pair(factory, client);

        using var refresh = Refresh(pair.RefreshToken, null);
        using var rejected = await client.SendAsync(refresh);
        await Assert_Token_Error(rejected, expectedError);

        if (!requireAllClients) {
            using var exchange = Exchange(await Mint_Code(factory, null), null);
            using var issued = await client.SendAsync(exchange);
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            using var body = JsonDocument.Parse(await issued.Content.ReadAsStreamAsync());
            var refreshToken = body.RootElement.GetProperty(Parameters.RefreshToken).GetString();
            Assert.False(string.IsNullOrWhiteSpace(refreshToken));

            using var unbound = Refresh(refreshToken, null);
            using var response = await client.SendAsync(unbound);
            await Assert_Bearer_Token(response);
        }
    }

    private static async Task Assert_Token_Error(
        HttpResponseMessage response,
        string              expectedError,
        CancellationToken   ct = default
    ) {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
        Assert.Equal(expectedError, body.RootElement.GetProperty(Parameters.Error).GetString());
        Assert.False(body.RootElement.TryGetProperty(Parameters.AccessToken, out _));
    }

    private static async Task Assert_Bearer_Token(HttpResponseMessage response, CancellationToken ct = default) {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
        Assert.Equal(Schemes.Bearer, body.RootElement.GetProperty(Parameters.TokenType).GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty(Parameters.AccessToken).GetString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pass_Through_As_Bearer_When_The_Authorize_Request_Commits_No_Key(bool remote) {
        var factory = new WebAppFactory()
            .WithEnvironment("Authenticated")
            .WithServices(services => {
                services.Configure<SchemataAuthorizationOptions>(options => options.AccessTokenFormat = TokenFormats.Jwt);
                Configure_Interaction_Authentication(services);
            })
            .WithRabbitMq(remote);
        await factory.RunAsync(async unusedToken => {
            var client = factory.CreateClient(new() { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new(InteractionAuthenticationHandler.SchemeName);

            // Wire leg 1: /connect/authorize without dpop_jkt — the advisor passes through and the
            // pipeline issues an interaction reference.
            var authorize = await client.GetAsync("/connect/authorize?client_id=code-client"
                + "&redirect_uri=https%3A%2F%2Flocalhost%2Fcallback"
                + "&response_type=code"
                + "&code_challenge=" + Challenge
                + "&code_challenge_method=S256");
            Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);

            var location = authorize.Headers.Location;
            Assert.NotNull(location);
            var interaction = System.Web.HttpUtility.ParseQueryString(location.Query);
            var code     = interaction[Parameters.Code];
            var codeType = interaction[Parameters.CodeType];
            Assert.NotNull(code);
            Assert.NotNull(codeType);
            var approve = await client.PostAsync(
                "/connect/interact",
                new FormUrlEncodedContent(new Dictionary<string, string> {
                    ["code"]      = code,
                    ["code_type"] = codeType,
                }));
            var approveBody = await approve.Content.ReadAsStringAsync();
            Assert.True(HttpStatusCode.Found == approve.StatusCode, approveBody);

            var callbackLocation = approve.Headers.Location;
            Assert.NotNull(callbackLocation);
            var callback = System.Web.HttpUtility.ParseQueryString(callbackLocation.Query);
            var callbackCode = callback[Parameters.Code];
            Assert.NotNull(callbackCode);

            // Wire leg 2: the code exchange carries no DPoP proof — plain Bearer with no cnf member.
            var response = await client.SendAsync(Post(new() {
                ["grant_type"]    = GrantTypes.AuthorizationCode,
                ["client_id"]     = "code-client",
                ["client_secret"] = "code-secret",
                ["code"]          = callbackCode,
                ["redirect_uri"]  = RedirectUri,
                ["code_verifier"] = Verifier,
            }, null));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var token = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
            Assert.Equal(Schemes.Bearer, token.GetProperty("token_type").GetString());
            var jwt = new JsonWebTokenHandler().ReadJsonWebToken(token.GetProperty("access_token").GetString());
            Assert.False(jwt.TryGetPayloadValue<JsonElement>(Claims.Cnf, out _));
        });
    }

    /// <summary>
    ///     Mints a code whose payload carries the committed thumbprint, by issuing through the
    ///     sign-in service the same way the interaction approval path does.
    /// </summary>
    private static async Task<string> Mint_Code(WebAppFactory factory, string? jkt) {
        using var scope  = factory.Services.CreateScope();
        var       signIn = scope.ServiceProvider.GetRequiredService<IAuthorizationSignInService>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            new List<Claim> {
                new(IdentityClaims.Subject, "users/u-1"),
                new(Claims.ClientId, "code-client"),
            }, "test"));

        var response = await signIn.IssueAsync(principal, new Dictionary<string, string?> {
            [Properties.GrantType]    = GrantTypes.AuthorizationCode,
            [Properties.ResponseType] = ResponseTypes.Code,
            [Properties.Scope]        = "openid offline_access",
            [Properties.GrantProfile] = GrantProfiles.OpenIdConnect,
            [Properties.RedirectUri]  = RedirectUri,
            [Properties.ResponseMode] = ResponseModes.Query,
            [Properties.DpopJkt]      = jkt,
        }, AuthorizationSignInResponseKind.Callback);
        Assert.NotNull(response.Callback);
        var mintedCode = response.Callback.Parameters[Parameters.Code];
        Assert.NotNull(mintedCode);
        return mintedCode;
    }

    private async Task<(string RefreshToken, string Jkt, string Nonce, RsaSecurityKey Key, Dictionary<string, object> Jwk)>
        Mint_Bound_Pair(WebAppFactory factory, HttpClient client) {
        var nonce        = await Warm_Nonce(client);
        var (key, jwk)   = Rsa_Key();
        var (proof, jkt) = Proof(key, jwk, nonce);
        var code         = await Mint_Code(factory, jkt);

        var response = await client.SendAsync(Exchange(code, proof));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var token = JsonDocument.Parse(await response.Content.ReadAsStreamAsync()).RootElement;
        var refreshToken = token.GetProperty("refresh_token").GetString();
        Assert.NotNull(refreshToken);
        return (
            refreshToken,
            jkt,
            nonce,
            key,
            jwk);
    }

    /// <summary>Triggers the §8 nonce challenge to learn the current server nonce value.</summary>
    private async Task<string> Warm_Nonce(HttpClient client) {
        var (proof, _) = Proof(null);

        var response = await client.SendAsync(Post(new() {
            ["grant_type"]    = GrantTypes.AuthorizationCode,
            ["client_id"]     = "code-client",
            ["client_secret"] = "code-secret",
            ["code"]          = "unused",
        }, proof));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        return response.Headers.GetValues(Headers.DpopNonce).Single();
    }

    private static HttpRequestMessage Exchange(string code, string? proof) {
        return Post(new() {
            ["grant_type"]    = GrantTypes.AuthorizationCode,
            ["client_id"]     = "code-client",
            ["client_secret"] = "code-secret",
            ["code"]          = code,
            ["redirect_uri"]  = RedirectUri,
        }, proof);
    }

    private static HttpRequestMessage Refresh(string refreshToken, string? proof) {
        return Post(new() {
            ["grant_type"]    = GrantTypes.RefreshToken,
            ["client_id"]     = "code-client",
            ["client_secret"] = "code-secret",
            ["refresh_token"] = refreshToken,
        }, proof);
    }

    private static HttpRequestMessage Post(Dictionary<string, string> fields, string? proof) {
        var request = new HttpRequestMessage(HttpMethod.Post, "/connect/token") {
            Content = new FormUrlEncodedContent(fields),
        };
        if (proof is not null) {
            request.Headers.Add("DPoP", proof);
        }

        return request;
    }

    private static HttpRequestMessage Form(string clientId, string clientSecret, string? proof) {
        return Post(new() {
            ["grant_type"]    = GrantTypes.ClientCredentials,
            ["client_id"]     = clientId,
            ["client_secret"] = clientSecret,
        }, proof);
    }

    private (RsaSecurityKey Key, Dictionary<string, object> Jwk) Rsa_Key() {
        var rsa        = RSA.Create(2048);
        _keys.Add(rsa);
        var parameters = rsa.ExportParameters(false);
        Assert.NotNull(parameters.Modulus);
        Assert.NotNull(parameters.Exponent);
        var jwk = new Dictionary<string, object> {
            ["kty"] = "RSA",
            ["n"]   = Base64UrlEncoder.Encode(parameters.Modulus),
            ["e"]   = Base64UrlEncoder.Encode(parameters.Exponent),
        };
        return (new(rsa), jwk);
    }

    private (string Proof, string Jkt) Proof(string? nonce) {
        var (key, jwk) = Rsa_Key();
        return Proof(key, jwk, nonce);
    }

    private static (string Proof, string Jkt) Proof(
        SecurityKey                key,
        Dictionary<string, object> jwk,
        string?                    nonce,
        string                     algorithm = "RS256"
    ) {
        var claims = new Dictionary<string, object> {
            ["jti"] = Guid.NewGuid().ToString(),
            ["htm"] = "POST",
            ["htu"] = Htu,
            ["iat"] = Anchor.ToUnixTimeSeconds(),
        };
        if (nonce is not null) {
            claims["nonce"] = nonce;
        }

        var proof = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor {
            TokenType              = "dpop+jwt",
            Claims                 = claims,
            SigningCredentials     = new(key, algorithm),
            AdditionalHeaderClaims = new Dictionary<string, object> { ["jwk"] = jwk },
        });

        var canonical = "{"
                      + string.Join(
                          ",",
                          jwk.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                             .Select(pair => $"\"{pair.Key}\":\"{pair.Value}\""))
                      + "}";
        var jkt = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

        return (proof, jkt);
    }

    private static void Configure_Interaction_Authentication(IServiceCollection services) {
        services.AddAuthentication(InteractionAuthenticationHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, InteractionAuthenticationHandler>(
                    InteractionAuthenticationHandler.SchemeName, _ => { });
    }

    /// <summary>Authenticates the resource owner for the interaction approval POST.</summary>
    private sealed class InteractionAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory                               logger,
        UrlEncoder                                   encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "ManagementTest";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (Request.Headers.Authorization != SchemeName) {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity([
                new(IdentityClaims.Subject, "users/u-1"),
            ], SchemeName));
            return Task.FromResult(AuthenticateResult.Success(new(principal, SchemeName)));
        }
    }

    public void Dispose() {
        foreach (var key in _keys) {
            key.Dispose();
        }
    }
}
