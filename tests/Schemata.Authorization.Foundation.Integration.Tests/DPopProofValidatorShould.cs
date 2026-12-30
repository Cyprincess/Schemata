using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Caching.Memory;
using Schemata.Caching.Skeleton;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public class DPopProofValidatorShould : IDisposable
{
    private const string TokenUri = "https://server.example.com/token";
    private static readonly DateTimeOffset Now = new(2026, 8, 26, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Now);
    private readonly MemoryCacheBackend _backend;
    private readonly CacheTokenStore<SchemataToken> _nonces;
    private readonly DPopProofValidator<SchemataToken> _validator;

    public DPopProofValidatorShould() {
        _backend = new(_clock);
        var cache = new CacheProvider(_backend, IdentityCacheKeyNormalizer.Instance);
        _nonces = new(cache, _clock);
        _validator = new(cache, _nonces, Options.Create(new DPopOptions()), _clock);
    }

    [Fact]
    public async Task Accept_Fresh_Proofs_From_The_Same_Ec_Key_Sequentially_And_Concurrently() {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var credentials = EcCredentials(ec);
        var jwk = EcJwk(ec);
        var expected = EcThumbprint(jwk);
        var first = Mint(credentials, jwk, "first");

        Assert.Equal(expected, await Validate(first));
        Assert.Equal(expected, await Validate(Mint(credentials, jwk, "second")));
        Assert.Equal(expected, await Validate(Mint(credentials, jwk, "third")));

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new Task<string>[3];
        for (var i = 0; i < pending.Length; i++) {
            var proof = Mint(credentials, jwk, $"parallel-{i}");
            pending[i] = Task.Run(async () => {
                await start.Task;
                return await Validate(proof);
            });
        }
        start.SetResult();

        Assert.All(await Task.WhenAll(pending), actual => Assert.Equal(expected, actual));

        var replay = await Assert.ThrowsAsync<OAuthException>(() => Validate(first));
        Assert.Equal(OAuthErrors.InvalidDpopProof, replay.Status);
        Assert.Equal(AuthorizationResources.DPOP_PROOF_REPLAYED, replay.ResourceKey);
    }

    [Fact]
    public async Task Reject_A_Wrong_Ec_Signature_And_Accept_The_Valid_Proof_Afterward() {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var jwk = EcJwk(key);

        var error = await Assert.ThrowsAsync<OAuthException>(
            () => Validate(Mint(EcCredentials(other), jwk, "retry")));

        Assert.Equal(OAuthErrors.InvalidDpopProof, error.Status);
        Assert.Equal(AuthorizationResources.DPOP_PROOF_SIGNATURE_INVALID, error.ResourceKey);
        Assert.Equal(EcThumbprint(jwk), await Validate(Mint(EcCredentials(key), jwk, "retry")));
    }

    [Theory]
    [InlineData("GET", TokenUri, AuthorizationResources.DPOP_PROOF_HTM_MISMATCH)]
    [InlineData("POST", "https://server.example.com/other", AuthorizationResources.DPOP_PROOF_HTU_MISMATCH)]
    public async Task Reject_A_Validly_Signed_Ec_Proof_Bound_To_A_Different_Request(
        string method, string uri, string reason
    ) {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var proof = Mint(EcCredentials(ec), EcJwk(ec), "bound");

        var error = await Assert.ThrowsAsync<OAuthException>(() => Validate(proof, method, uri));

        Assert.Equal(OAuthErrors.InvalidDpopProof, error.Status);
        Assert.Equal(reason, error.ResourceKey);
    }

    [Fact]
    public async Task Accept_A_Valid_Rsa_Proof_And_Return_The_Key_Thumbprint() {
        using var rsa = RSA.Create(2048);
        var jwk = RsaJwk(rsa);
        var proof = Mint(Credentials(new RsaSecurityKey(rsa), "RS256"), jwk, "rsa");

        Assert.Equal(RsaThumbprint(jwk), await Validate(proof));
        await AssertRejected(proof, AuthorizationResources.DPOP_PROOF_REPLAYED);
    }

    [Fact]
    public async Task Reject_A_Signed_Proof_With_A_NumericDate_Outside_The_Representable_Range() {
        using var rsa = RSA.Create(2048);
        var proof = Mint(Credentials(new RsaSecurityKey(rsa), "RS256"), RsaJwk(rsa), rawIat: long.MaxValue);
        var cache = new Mock<ICacheProvider>(MockBehavior.Strict);
        var validator = new DPopProofValidator<SchemataToken>(cache.Object, _nonces, Options.Create(new DPopOptions()), _clock);

        var error = await Assert.ThrowsAsync<OAuthException>(() => validator.ValidateAsync(proof, "POST", new(TokenUri), null, null, "client-1"));

        Assert.Equal(OAuthErrors.InvalidDpopProof, error.Status);
        Assert.Equal(AuthorizationResources.DPOP_PROOF_TIME_WINDOW, error.ResourceKey);
        Assert.Empty(cache.Invocations);
    }

    [Fact]
    public async Task Reject_A_Valid_Signature_When_The_Rsa_Jwk_Also_Discloses_Its_Private_Exponent() {
        using var rsa = RSA.Create(2048);
        var credentials = Credentials(new RsaSecurityKey(rsa), "RS256");
        var jwk = RsaJwk(rsa);
        jwk["d"] = Base64UrlEncoder.Encode(rsa.ExportParameters(true).D!);

        await AssertRejected(Mint(credentials, jwk), AuthorizationResources.DPOP_PROOF_PRIVATE_KEY);

        jwk.Remove("d");
        Assert.Equal(RsaThumbprint(jwk), await Validate(Mint(credentials, jwk)));
    }

    [Fact]
    public async Task Reject_An_Rsa_Proof_Signed_By_A_Different_Key_Without_Burning_Its_Jti() {
        using var key = RSA.Create(2048);
        using var other = RSA.Create(2048);
        var jwk = RsaJwk(key);

        await AssertRejected(Mint(Credentials(new RsaSecurityKey(other), "RS256"), jwk),
            AuthorizationResources.DPOP_PROOF_SIGNATURE_INVALID);

        Assert.Equal(RsaThumbprint(jwk), await Validate(Mint(Credentials(new RsaSecurityKey(key), "RS256"), jwk)));
    }

    [Fact]
    public async Task Reject_An_Ec_Proof_Whose_Public_Point_Is_Off_The_Curve() {
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var x = new byte[32];
        var y = new byte[32];
        y[0] = 0x02;
        var jwk = new Dictionary<string, object> {
            ["kty"] = "EC", ["crv"] = "P-256", ["x"] = Base64UrlEncoder.Encode(x), ["y"] = Base64UrlEncoder.Encode(y),
        };

        await AssertRejected(Mint(EcCredentials(ec), jwk), AuthorizationResources.DPOP_PROOF_SIGNATURE_INVALID);
    }

    [Theory]
    [InlineData("GET", TokenUri, AuthorizationResources.DPOP_PROOF_HTM_MISMATCH)]
    [InlineData("POST", "https://server.example.com/other", AuthorizationResources.DPOP_PROOF_HTU_MISMATCH)]
    public async Task Reject_A_Validly_Signed_Rsa_Proof_Bound_To_A_Different_Request(string method, string uri, string reason) {
        using var rsa = RSA.Create(2048);
        var proof = Mint(Credentials(new RsaSecurityKey(rsa), "RS256"), RsaJwk(rsa));

        await AssertRejected(proof, reason, method, uri);
    }

    [Fact]
    public async Task Match_A_Proof_Target_Only_When_It_Includes_The_Request_Path_Base() {
        const string withBase = "https://server.example.com/tenant-a/token";
        using var rsa = RSA.Create(2048);
        var credentials = Credentials(new RsaSecurityKey(rsa), "RS256");
        var jwk = RsaJwk(rsa);

        Assert.Equal(RsaThumbprint(jwk), await Validate(Mint(credentials, jwk, htu: withBase), uri: withBase));
        await AssertRejected(Mint(credentials, jwk, "missing-base"), AuthorizationResources.DPOP_PROOF_HTU_MISMATCH, uri: withBase);
    }

    [Fact]
    public async Task Reject_A_Proof_Target_Claim_That_Contains_A_Query() {
        using var rsa = RSA.Create(2048);
        var proof = Mint(Credentials(new RsaSecurityKey(rsa), "RS256"), RsaJwk(rsa), htu: TokenUri + "?grant_type=authorization_code");

        await AssertRejected(proof, AuthorizationResources.DPOP_PROOF_HTU_MISMATCH);
    }

    [Theory]
    [InlineData(-31)]
    [InlineData(31)]
    public async Task Reject_A_Proof_Outside_The_Iat_Window(int offsetSeconds) {
        using var rsa = RSA.Create(2048);
        var proof = Mint(Credentials(new RsaSecurityKey(rsa), "RS256"), RsaJwk(rsa), iat: Now.AddSeconds(offsetSeconds));

        await AssertRejected(proof, AuthorizationResources.DPOP_PROOF_TIME_WINDOW);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("other-token")]
    public async Task Reject_A_Missing_Or_Wrong_Access_Token_Hash(string? hashedToken) {
        using var rsa = RSA.Create(2048);
        var proof = Mint(Credentials(new RsaSecurityKey(rsa), "RS256"), RsaJwk(rsa),
            ath: hashedToken is null ? null : ThumbprintOf(hashedToken));

        await AssertRejected(proof, AuthorizationResources.DPOP_PROOF_ATH_MISMATCH, accessToken: "token-1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("stale-nonce")]
    public async Task Require_The_Current_Server_Nonce_Without_Burning_The_Rejected_Proof_Id(string? nonce) {
        const string current = "server-nonce";
        await _nonces.GetOrCreateAsync(null, "dpop", "client-1", current, TimeSpan.FromMinutes(1));
        using var rsa = RSA.Create(2048);
        var credentials = Credentials(new RsaSecurityKey(rsa), "RS256");
        var jwk = RsaJwk(rsa);
        var proof = Mint(credentials, jwk, nonce: nonce);

        var error = await Assert.ThrowsAsync<OAuthException>(() => Validate(proof, nonceProvider: "dpop"));

        Assert.Equal(OAuthErrors.UseDpopNonce, error.Status);
        Assert.Equal(AuthorizationResources.DPOP_PROOF_NONCE_MISMATCH, error.ResourceKey);
        Assert.Equal(RsaThumbprint(jwk), await Validate(Mint(credentials, jwk, nonce: current), nonceProvider: "dpop"));
    }

    [Theory]
    [InlineData(TokenUri + "?grant_type=authorization_code")]
    [InlineData(TokenUri + "#fragment")]
    [InlineData("https://Server.Example.COM/token")]
    public async Task Match_The_Proof_To_The_Normalized_Incoming_Target(string incoming) {
        using var rsa = RSA.Create(2048);
        var jwk = RsaJwk(rsa);
        var proof = Mint(Credentials(new RsaSecurityKey(rsa), "RS256"), jwk);

        Assert.Equal(RsaThumbprint(jwk), await Validate(proof, uri: incoming));
    }

    [Fact]
    public async Task Accept_A_Proof_Bound_To_The_Presented_Access_Token() {
        using var rsa = RSA.Create(2048);
        var jwk = RsaJwk(rsa);
        var proof = Mint(Credentials(new RsaSecurityKey(rsa), "RS256"), jwk, ath: ThumbprintOf("token-1"));

        Assert.Equal(RsaThumbprint(jwk), await Validate(proof, accessToken: "token-1"));
    }

    [Fact]
    public async Task Reserve_Replay_Markers_For_Each_Proofs_Remaining_Acceptance_Window() {
        var lifetimes = new List<TimeSpan?>();
        var cache = new Mock<ICacheProvider>(MockBehavior.Strict);
        cache.Setup(value => value.TryAddAsync(It.IsAny<string>(), It.IsAny<byte[]>(),
            It.IsAny<CacheEntryOptions>(), It.IsAny<CancellationToken>()))
            .Callback((string _, byte[] _, CacheEntryOptions options, CancellationToken _) =>
                lifetimes.Add(options.AbsoluteExpirationRelativeToNow))
            .ReturnsAsync(true);
        var validator = new DPopProofValidator<SchemataToken>(cache.Object, _nonces, Options.Create(new DPopOptions()), _clock);
        using var rsa = RSA.Create(2048);
        var jwk = RsaJwk(rsa);
        var credentials = Credentials(new RsaSecurityKey(rsa), "RS256");

        await validator.ValidateAsync(Mint(credentials, jwk, "current"), "POST", new(TokenUri), null, null, "client-1");
        await validator.ValidateAsync(Mint(credentials, jwk, "future", iat: Now.AddSeconds(10)), "POST", new(TokenUri), null, null, "client-1");

        Assert.Equal(new TimeSpan?[] { TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(40) }, lifetimes);
    }

    [Fact]
    public async Task Reserve_A_One_Millisecond_Marker_When_One_Tick_Remains() {
        _clock.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
        var cache = new Mock<ICacheProvider>(MockBehavior.Strict);
        var ttl = TimeSpan.FromMilliseconds(1);
        cache.Setup(value => value.TryAddAsync(It.IsAny<string>(), It.IsAny<byte[]>(),
            It.Is<CacheEntryOptions>(options => options.AbsoluteExpirationRelativeToNow == ttl), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var validator = new DPopProofValidator<SchemataToken>(cache.Object, _nonces, Options.Create(new DPopOptions()), _clock);
        using var rsa = RSA.Create(2048);
        var jwk = RsaJwk(rsa);
        var proof = Mint(Credentials(new RsaSecurityKey(rsa), "RS256"), jwk);

        Assert.Equal(RsaThumbprint(jwk), await validator.ValidateAsync(proof, "POST", new(TokenUri), null, null, "client-1"));
        Assert.Single(cache.Invocations);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Reject_Proof_At_Or_After_Its_Deadline_Without_Writing_A_Marker(long elapsedTicks) {
        _clock.Advance(TimeSpan.FromSeconds(30) + TimeSpan.FromTicks(elapsedTicks));
        var cache = new Mock<ICacheProvider>(MockBehavior.Strict);
        var validator = new DPopProofValidator<SchemataToken>(cache.Object, _nonces, Options.Create(new DPopOptions()), _clock);
        using var rsa = RSA.Create(2048);
        var proof = Mint(Credentials(new RsaSecurityKey(rsa), "RS256"), RsaJwk(rsa));

        var error = await Assert.ThrowsAsync<OAuthException>(() => validator.ValidateAsync(proof, "POST", new(TokenUri), null, null, "client-1"));

        Assert.Equal(OAuthErrors.InvalidDpopProof, error.Status);
        Assert.Equal(AuthorizationResources.DPOP_PROOF_TIME_WINDOW, error.ResourceKey);
        Assert.Empty(cache.Invocations);
    }

    private async Task AssertRejected(string proof, string reason, string method = "POST", string uri = TokenUri, string? accessToken = null) {
        var error = await Assert.ThrowsAsync<OAuthException>(() => Validate(proof, method, uri, accessToken));

        Assert.Equal(OAuthErrors.InvalidDpopProof, error.Status);
        Assert.Equal(reason, error.ResourceKey);
    }

    private Task<string> Validate(string proof, string method = "POST", string uri = TokenUri, string? accessToken = null, string? nonceProvider = null) =>
        _validator.ValidateAsync(proof, method, new(uri), accessToken, nonceProvider, "client-1");

    private static SigningCredentials EcCredentials(ECDsa key) => Credentials(new ECDsaSecurityKey(key), "ES256");

    private static SigningCredentials Credentials(SecurityKey key, string algorithm) => new(key, algorithm) {
        CryptoProviderFactory = new() { CacheSignatureProviders = false },
    };

    private static Dictionary<string, object> EcJwk(ECDsa key) {
        var parameters = key.ExportParameters(false);
        return new() {
            ["kty"] = "EC",
            ["crv"] = "P-256",
            ["x"]   = Base64UrlEncoder.Encode(parameters.Q.X),
            ["y"]   = Base64UrlEncoder.Encode(parameters.Q.Y),
        };
    }

    private static Dictionary<string, object> RsaJwk(RSA key) {
        var parameters = key.ExportParameters(false);
        return new() {
            ["kty"] = "RSA", ["n"] = Base64UrlEncoder.Encode(parameters.Modulus), ["e"] = Base64UrlEncoder.Encode(parameters.Exponent),
        };
    }

    private static string RsaThumbprint(Dictionary<string, object> jwk) =>
        ThumbprintOf($$"""{"e":"{{jwk["e"]}}","kty":"RSA","n":"{{jwk["n"]}}"}""");

    private static string EcThumbprint(Dictionary<string, object> jwk) =>
        ThumbprintOf($$"""{"crv":"P-256","kty":"EC","x":"{{jwk["x"]}}","y":"{{jwk["y"]}}"}""");

    private static string ThumbprintOf(string canonicalJson) =>
        Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));

    private static string Mint(
        SigningCredentials credentials, Dictionary<string, object> jwk, string jti = "unique", string htu = TokenUri,
        DateTimeOffset? iat = null, string? ath = null, string? nonce = null, long? rawIat = null
    ) {
        var claims = new Dictionary<string, object> {
            ["jti"] = jti, ["htm"] = "POST", ["htu"] = htu, ["iat"] = rawIat ?? (iat ?? Now).ToUnixTimeSeconds(),
        };
        if (ath is not null) claims["ath"] = ath;
        if (nonce is not null) claims["nonce"] = nonce;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor {
            TokenType              = TokenMediaTypes.DpopJwt,
            Claims                 = claims,
            SigningCredentials     = credentials,
            AdditionalHeaderClaims = new Dictionary<string, object> { ["jwk"] = jwk },
        });
    }

    public void Dispose() => _backend.Dispose();
}
