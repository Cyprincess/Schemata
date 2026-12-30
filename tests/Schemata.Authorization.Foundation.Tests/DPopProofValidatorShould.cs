using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Caching.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class DPopProofValidatorShould
{
    private const string TokenUri = "https://server.example.com/token";
    private static readonly DateTimeOffset Now = new(2026, 8, 26, 0, 0, 0, TimeSpan.Zero);

    private const string GoldenRsaN =
        "2KIf-Gl90PM3bSaO75TQvt5G3ixNWxTKrmVOV7hKs56TxVbncCA2n9WHLkJUq8BM-OmaXZCQThzvDUTWOxSANP3L1GqIcG6vZMCbte73E4iD4mxTI6V5cQgJK_ui3fmWSmoeeBuP3vOayFAgmP25UOcMDaZdNycyeHvECPgbXbjs3LgJlyO5J3BG4SbSJvJi2Jyib2GfQyyX2NdDZm-q2NvZNylKq9KovlIMm5ngVnQV0PDZAocE9-SrPStbT6BvBHDC7_weDdfw4fy5iKuqEPpf8YobEc6xDoh8xYgILeFiXRJ99ajcGUKrCpqpfCzLK5qS7WhHpJ_iC0cY2YRtlQ";
    private const string GoldenRsaE = "AQAB";

    private const string GoldenEcCrv = "P-256";
    private const string GoldenEcX   = "3uLrvSVYox6avk7J6eBIkJtLe0ZEkJ2Owqx3y5-ures";
    private const string GoldenEcY   = "5b_l5BIG50biBcvhW4mFKpFy4VS3ulQX0CUDcul8fFg";

    private static readonly object PublicKey = new { kty = "RSA", n = GoldenRsaN, e = GoldenRsaE };

    [Theory]
    [InlineData("not-a-jwt")]
    [InlineData("")]
    [InlineData("!!!.!!!.!!!")]
    public async Task Reject_A_Non_Jwt_Proof(string proof) {
        await AssertRejected(proof, AuthorizationResources.DPOP_PROOF_MALFORMED);
    }

    [Theory]
    [InlineData("JWT")]
    [InlineData(null)]
    public async Task Reject_A_Wrong_Or_Missing_Typ_Header(string? typ) {
        var header = new Dictionary<string, object> { ["alg"] = "RS256", ["jwk"] = PublicKey };
        if (typ is not null) header["typ"] = typ;

        await AssertRejected(Proof(header), AuthorizationResources.DPOP_PROOF_TYPE_MISMATCH);
    }

    [Fact]
    public async Task Reject_A_Proof_Missing_A_Required_Claim() {
        var proof = Proof(new { alg = "RS256", typ = TokenMediaTypes.DpopJwt, jwk = PublicKey }, includeJti: false);

        await AssertRejected(proof, AuthorizationResources.DPOP_PROOF_CLAIMS_REQUIRED);
    }

    [Theory]
    [InlineData("HS256", "c2ln")]
    [InlineData("none", "")]
    public async Task Reject_A_Mac_Algorithm_Or_An_Unsecured_Proof(string algorithm, string signature) {
        var proof = Proof(new { alg = algorithm, typ = TokenMediaTypes.DpopJwt, jwk = PublicKey }, signature: signature);

        await AssertRejected(proof, AuthorizationResources.DPOP_PROOF_ALGORITHM_REJECTED);
    }

    [Fact]
    public async Task Reject_An_Algorithm_Outside_The_Host_Allow_List() {
        var options = new DPopOptions();
        options.SigningAlgorithms.Clear();
        options.SigningAlgorithms.Add("ES256");
        var proof = Proof(new { alg = "RS256", typ = TokenMediaTypes.DpopJwt, jwk = PublicKey });

        await AssertRejected(proof, AuthorizationResources.DPOP_PROOF_ALGORITHM_REJECTED, options);
    }

    [Fact]
    public async Task Reject_A_Proof_Without_A_Jwk_Header() {
        await AssertRejected(Proof(new { alg = "RS256", typ = TokenMediaTypes.DpopJwt }), AuthorizationResources.DPOP_PROOF_JWK_REQUIRED);
    }

    [Fact]
    public async Task Reject_A_Structurally_Invalid_Jwk() {
        await AssertRejected(Proof(new { alg = "RS256", typ = TokenMediaTypes.DpopJwt, jwk = "[" }), AuthorizationResources.DPOP_PROOF_JWK_REQUIRED);
    }

    [Fact]
    public async Task Reject_A_Jwk_Disclosing_A_Symmetric_Key() {
        var jwk = new { kty = "oct", k = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" };
        var proof = Proof(new { alg = "RS256", typ = TokenMediaTypes.DpopJwt, jwk });

        await AssertRejected(proof, AuthorizationResources.DPOP_PROOF_PRIVATE_KEY);
    }

    [Fact]
    public void Compute_The_Rfc_7638_Thumbprint_Of_A_Fixed_Rsa_Key() {
        var jwk = new JsonWebKey(JsonSerializer.Serialize(PublicKey));

        Assert.Equal("UeUL5ItkgrAwyh5R7wNL4UXVU6vtQtIfVDLiL7SYMiE", DPopProofValidator<SchemataToken>.ComputeThumbprint(jwk));
    }

    [Fact]
    public void Compute_The_Rfc_7638_Thumbprint_Of_A_Fixed_Ec_Key() {
        var jwk = new JsonWebKey(JsonSerializer.Serialize(new { kty = "EC", crv = GoldenEcCrv, x = GoldenEcX, y = GoldenEcY }));

        Assert.Equal("sYai32O3nlw8PKMSG-zmNJpZJO1T8Kt325Rdw_ZfHLU", DPopProofValidator<SchemataToken>.ComputeThumbprint(jwk));
    }

    private static string Proof(object header, bool includeJti = true, string signature = "c2ln") {
        var claims = new Dictionary<string, object> { ["htm"] = "POST", ["htu"] = TokenUri, ["iat"] = Now.ToUnixTimeSeconds() };
        if (includeJti) claims["jti"] = "unique";
        return $"{Base64UrlEncoder.Encode(JsonSerializer.Serialize(header))}.{Base64UrlEncoder.Encode(JsonSerializer.Serialize(claims))}.{signature}";
    }

    private static async Task AssertRejected(string proof, string reason, DPopOptions? options = null) {
        var cache = new Mock<ICacheProvider>(MockBehavior.Strict);
        var validator = new DPopProofValidator<SchemataToken>(cache.Object, Mock.Of<ITokenStore<SchemataToken>>(),
            Options.Create(options ?? new DPopOptions()), new FakeTimeProvider(Now));

        var error = await Assert.ThrowsAsync<OAuthException>(() => validator.ValidateAsync(proof, "POST", new(TokenUri), null, null, "client-1"));

        Assert.Equal(OAuthErrors.InvalidDpopProof, error.Status);
        Assert.Equal(reason, error.ResourceKey);
        Assert.Empty(cache.Invocations);
    }
}
