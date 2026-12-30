using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Caching.Skeleton;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;
using static Schemata.Security.Skeleton.SecurityConstants;

namespace Schemata.Authorization.Foundation.Tests;

public sealed class JwksHandlerShould
{
    private const string Issuer = "https://as.example";
    private static readonly DateTimeOffset Now = new(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly string[] PrivateMembers = ["d", "p", "q", "dp", "dq", "qi", "oth", "k", "key_ops"];
    private static readonly JsonSerializerOptions WireOptions = new() {
        DictionaryKeyPolicy    = JsonNamingPolicy.SnakeCaseLower,
        PropertyNamingPolicy   = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    [Fact]
    public async Task Publishes_Only_Public_Parameters_For_Rsa_Signing_And_Encryption() {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        using var json = await GetWireAsync([Row("signer", Usages.Signing, pem), Row("recipient", Usages.Encryption, pem)]);
        var keys = json.RootElement.GetProperty("keys").EnumerateArray().ToArray();

        Assert.Equal([("recipient", "enc"), ("signer", "sig")], PublicKeys(json));
        Assert.Equal(SigningAlgorithms.RsaSha256, keys.Single(key => key.GetProperty("use").GetString() == "sig").GetProperty("alg").GetString());
        Assert.Equal(EncryptionAlgorithms.RsaOaep, keys.Single(key => key.GetProperty("use").GetString() == "enc").GetProperty("alg").GetString());
        var parameters = rsa.ExportParameters(false);
        Assert.All(keys, key => {
            Assert.Equal(["alg", "e", "kid", "kty", "n", "use"], MemberNames(key));
            Assert.Equal("RSA", key.GetProperty("kty").GetString());
            Assert.Equal(Base64UrlEncoder.Encode(parameters.Modulus!), key.GetProperty("n").GetString());
            Assert.Equal(Base64UrlEncoder.Encode(parameters.Exponent!), key.GetProperty("e").GetString());
        });
    }

    [Fact]
    public async Task Publishes_Only_Public_Parameters_For_Ecdsa_Signing() {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var row = Row("ec-signer", Usages.Signing, ecdsa.ExportPkcs8PrivateKeyPem());
        row.Algorithm = Algorithms.P256;
        using var json = await GetWireAsync([row]);
        var entry = Assert.Single(json.RootElement.GetProperty("keys").EnumerateArray());

        Assert.Equal(["alg", "crv", "kid", "kty", "use", "x", "y"], MemberNames(entry));
        Assert.Equal("EC", entry.GetProperty("kty").GetString());
        Assert.Equal("sig", entry.GetProperty("use").GetString());
        Assert.Equal(SigningAlgorithms.EcdsaSha256, entry.GetProperty("alg").GetString());
        Assert.Equal("ec-signer", entry.GetProperty("kid").GetString());
        Assert.Equal("P-256", entry.GetProperty("crv").GetString());
        var parameters = ecdsa.ExportParameters(false);
        Assert.Equal(Base64UrlEncoder.Encode(parameters.Q.X!), entry.GetProperty("x").GetString());
        Assert.Equal(Base64UrlEncoder.Encode(parameters.Q.Y!), entry.GetProperty("y").GetString());
    }

    [Fact]
    public async Task Publishes_Retired_Signing_Without_A_Retirement_Date_But_Not_Revoked_Signing() {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        using var json = await GetWireAsync([
            Row("current", Usages.Signing, pem),
            Row("undated", Usages.Signing, pem, Statuses.Retired),
            Row("revoked", Usages.Signing, pem, Statuses.Revoked),
        ]);

        Assert.Equal([("current", "sig"), ("undated", "sig")], PublicKeys(json));
    }

    [Fact]
    public async Task Returns_Empty_Keys_When_Only_Symmetric_Signing_Is_Configured() {
        using var json = await GetWireAsync([Secret("hmac", Usages.Signing)]);

        Assert.Empty(PublicKeys(json));
    }

    [Fact]
    public async Task Rejects_Missing_Issuer_Signing_Configuration() {
        await Assert.ThrowsAsync<InvalidOperationException>(() => GetWireAsync([]));
    }

    [Fact]
    public async Task Publishes_Each_Active_Signing_Key_In_Store_Order() {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        using var json = await GetWireAsync([Row("second", Usages.Signing, pem), Row("first", Usages.Signing, pem)]);
        var keys = json.RootElement.GetProperty("keys").EnumerateArray().ToArray();

        Assert.Equal(["second", "first"], keys.Select(key => key.GetProperty("kid").GetString()));
        Assert.All(keys, key => {
            Assert.Equal("sig", key.GetProperty("use").GetString());
            Assert.Equal(SigningAlgorithms.RsaSha256, key.GetProperty("alg").GetString());
        });
    }

    [Theory]
    [InlineData(0, false, true, true)]
    [InlineData(1, true, false, true)]
    [InlineData(2, true, false, false)]
    public async Task Filters_Each_Key_By_Usage_State_Material_And_Time(
        int elapsedHours, bool activated, bool retiring, bool retained
    ) {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        var signer = Row("a-signer", Usages.Signing, rsa.ExportSubjectPublicKeyInfoPem());
        signer.Kind = Kinds.PublicKey;
        var future = Row("d-future", Usages.Signing, pem);
        future.ActivationTime = Now.AddHours(1).UtcDateTime;
        var expiring = Row("f-expiring", Usages.Encryption, pem);
        expiring.RetirementTime = Now.AddHours(1).UtcDateTime;
        var futureRecipient = Row("g-future-recipient", Usages.Encryption, pem);
        futureRecipient.ActivationTime = Now.AddHours(1).UtcDateTime;
        var retired = Row("c-retained", Usages.Signing, pem, Statuses.Retired);
        retired.RetirementTime = Now.UtcDateTime;
        var retiredRecipient = Row("retired-recipient", Usages.Encryption, pem, Statuses.Retired);
        retiredRecipient.RetirementTime = Now.UtcDateTime;
        var expired = Row("expired", Usages.Signing, pem, Statuses.Retired);
        expired.RetirementTime = Now.AddHours(-3).UtcDateTime;
        var publicRecipient = Row("public-recipient", Usages.Encryption, rsa.ExportSubjectPublicKeyInfoPem());
        publicRecipient.Kind = Kinds.PublicKey;
        var foreignIssuer = Row("foreign-issuer", Usages.Signing, pem);
        foreignIssuer.Parent = "https://other.example";
        var expected = new List<(string?, string?)> { ("a-signer", "sig"), ("b-staged", "sig") };
        if (retained) expected.Add(("c-retained", "sig"));
        if (activated) expected.Add(("d-future", "sig"));
        expected.Add(("e-recipient", "enc"));
        if (retiring) expected.Add(("f-expiring", "enc"));
        if (activated) expected.Add(("g-future-recipient", "enc"));

        using var json = await GetWireAsync([
            signer, Row("b-staged", Usages.Signing, pem, Statuses.Staged), retired, future,
            Row("e-recipient", Usages.Encryption, pem), expiring, futureRecipient, retiredRecipient, expired,
            Row("revoked-signing", Usages.Signing, pem, Statuses.Revoked),
            Row("revoked-encryption", Usages.Encryption, pem, Statuses.Revoked),
            Row("staged-encryption", Usages.Encryption, pem, Statuses.Staged),
            Secret("hmac", Usages.Signing), Secret("staged-hmac", Usages.Signing, Statuses.Staged),
            Secret("aes", Usages.Encryption), publicRecipient, foreignIssuer, Row("other-use", "other", pem),
        ], Now.AddHours(elapsedHours), TimeSpan.FromHours(2));

        Assert.Equal(expected, PublicKeys(json));
        Assert.All(json.RootElement.GetProperty("keys").EnumerateArray(), key =>
            Assert.DoesNotContain(key.EnumerateObject(), member => PrivateMembers.Contains(member.Name)));
    }

    [Theory]
    [InlineData(13, true)]
    [InlineData(14, false)]
    public async Task Publishes_Retired_Signing_Until_The_Default_Retention_Boundary(int days, bool published) {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        var retired = Row("retired", Usages.Signing, pem, Statuses.Retired);
        retired.RetirementTime = Now.UtcDateTime;

        using var json = await GetWireAsync([Row("current", Usages.Signing, pem), retired], Now.AddDays(days));

        (string?, string?)[] expected = published ? [("current", "sig"), ("retired", "sig")] : [("current", "sig")];
        Assert.Equal(expected, PublicKeys(json));
    }

    [Fact]
    public async Task Publishes_Replacement_Encryption_Only_Once_Activated_And_Removes_Its_Predecessor() {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        var next = Row("next", Usages.Encryption, pem, Statuses.Staged);
        var previous = Row("previous", Usages.Encryption, pem);
        SchemataSecurity[] rows = [Row("signer", Usages.Signing, pem), next, previous];

        using var staged = await GetWireAsync(rows);
        Assert.Equal([("previous", "enc"), ("signer", "sig")], PublicKeys(staged));

        next.Status = Statuses.Valid;
        next.ActivationTime = Now.UtcDateTime;
        previous.Status = Statuses.Retired;
        previous.RetirementTime = Now.UtcDateTime;
        using var activated = await GetWireAsync(rows);
        Assert.Equal([("next", "enc"), ("signer", "sig")], PublicKeys(activated));
    }

    [Fact]
    public async Task Publishes_Each_Eligible_Asymmetric_Key_From_A_Mixed_Jwk_Set() {
        using var rsa = RSA.Create(2048);
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = rsa.ExportParameters(false);
        var point = ec.ExportParameters(false).Q;
        var n = Base64UrlEncoder.Encode(parameters.Modulus!);
        var e = Base64UrlEncoder.Encode(parameters.Exponent!);
        var x = Base64UrlEncoder.Encode(point.X!);
        var y = Base64UrlEncoder.Encode(point.Y!);
        var row = Row("document", Usages.Signing, $$"""
            {"keys":[
              {"kty":"oct","kid":"symmetric","k":"c2hhcmVk"},
              {"kty":"RSA","kid":"verify","use":"sig","key_ops":["verify"],"n":"{{n}}","e":"{{e}}"},
              {"kty":"RSA","kid":"encrypt","use":"enc","n":"{{n}}","e":"{{e}}"},
              {"kty":"RSA","kid":"wrap-only","key_ops":["wrapKey"],"n":"{{n}}","e":"{{e}}"},
              {"kty":"RSA","kid":"second","n":"{{n}}","e":"{{e}}","d":"AQ"},
              {"kty":"RSA","kid":"wrong-operation","alg":"RSA-OAEP","n":"{{n}}","e":"{{e}}"},
              {"kty":"RSA","kid":"incomplete","n":"{{n}}"},
              {"kty":"EC","kid":"ecdsa","alg":"ES256","crv":"P-256","x":"{{x}}","y":"{{y}}"},
              {"kty":"EC","kid":"wrong-curve","alg":"ES384","crv":"P-256","x":"{{x}}","y":"{{y}}"},
              {"kty":"EC","kid":"wrong-family","crv":"P-256","x":"{{x}}","y":"{{y}}"}
            ]}
            """);
        row.Kind = Kinds.Jwks;
        row.Algorithm = SigningAlgorithms.RsaSha256;
        using var json = await GetWireAsync([row]);

        Assert.Equal([("ecdsa", "sig"), ("second", "sig"), ("verify", "sig")], PublicKeys(json));
        Assert.All(json.RootElement.GetProperty("keys").EnumerateArray(), key => {
            if (key.GetProperty("kid").GetString() == "ecdsa") {
                Assert.Equal(["alg", "crv", "kid", "kty", "use", "x", "y"], MemberNames(key));
                Assert.Equal("ES256", key.GetProperty("alg").GetString());
                Assert.Equal(x, key.GetProperty("x").GetString());
                Assert.Equal(y, key.GetProperty("y").GetString());
            } else {
                Assert.Equal(["alg", "e", "kid", "kty", "n", "use"], MemberNames(key));
                Assert.Equal("RS256", key.GetProperty("alg").GetString());
                Assert.Equal(n, key.GetProperty("n").GetString());
                Assert.Equal(e, key.GetProperty("e").GetString());
            }
        });
    }

    [Fact]
    public async Task Keeps_A_Jwk_Set_Members_Kid_When_A_Sibling_Is_Added() {
        using var rsa = RSA.Create(2048);
        var parameters = rsa.ExportParameters(false);
        var n = Base64UrlEncoder.Encode(parameters.Modulus!);
        var e = Base64UrlEncoder.Encode(parameters.Exponent!);
        var member = $$"""{"kty":"RSA","kid":"member","n":"{{n}}","e":"{{e}}"}""";
        var row = Row("document", Usages.Signing, $$"""{"keys":[{{member}}]}""");
        row.Kind = Kinds.Jwks;

        using var singleton = await GetWireAsync([row]);
        Assert.Equal([("member", "sig")], PublicKeys(singleton));

        row.Value = $$"""{"keys":[{{member}},{"kty":"oct","kid":"hidden","k":"c2hhcmVk"}]}""";
        using var mixed = await GetWireAsync([row]);
        Assert.Equal([("member", "sig")], PublicKeys(mixed));
    }

    [Theory]
    [InlineData(Kinds.Jwk, "standalone")]
    [InlineData(Kinds.JwksUri, null)]
    public async Task Only_Uses_A_Row_Kid_As_A_Fallback_For_Standalone_Material(string kind, string? kid) {
        using var rsa = RSA.Create(2048);
        var parameters = rsa.ExportParameters(false);
        var n = Base64UrlEncoder.Encode(parameters.Modulus!);
        var e = Base64UrlEncoder.Encode(parameters.Exponent!);
        var member = $$"""{"kty":"RSA","n":"{{n}}","e":"{{e}}"}""";
        var row = Row("standalone", Usages.Signing, member);
        row.Kind = kind;
        string? cached = null;
        if (kind == Kinds.JwksUri) {
            row.Value = "https://keys.example/issuer";
            cached = $$"""{"keys":[{{member}}]}""";
        }

        using var document = await GetWireAsync([row], cached: cached);
        var key = Assert.Single(document.RootElement.GetProperty("keys").EnumerateArray());
        Assert.Equal("sig", key.GetProperty("use").GetString());
        Assert.Equal(n, key.GetProperty("n").GetString());
        if (kid is null) {
            Assert.False(key.TryGetProperty("kid", out _));
        } else {
            Assert.Equal(kid, key.GetProperty("kid").GetString());
        }
    }

    private static SchemataSecurity Row(string kid, string usage, string value, string status = Statuses.Valid) => new() {
        Parent = Issuer, Kid = kid, Usage = usage, Value = value, Status = status,
        Kind = Kinds.PrivateKey, Algorithm = Algorithms.Rsa,
    };

    private static SchemataSecurity Secret(string kid, string usage, string status = Statuses.Valid) {
        var row = Row(kid, usage, "shared-material-for-the-test-only", status);
        row.Kind = Kinds.Secret;
        row.Algorithm = usage == Usages.Signing ? SigningAlgorithms.HmacSha256 : EncryptionAlgorithms.A256Kw;
        return row;
    }

    private static async Task<JsonDocument> GetWireAsync(
        SchemataSecurity[] rows, DateTimeOffset? now = null, TimeSpan? retention = null, string? cached = null
    ) {
        var store = new Mock<ISecurityStore<SchemataSecurity>>(MockBehavior.Strict);
        store.Setup(s => s.ListByParentAsync(Issuer, null, It.IsAny<string>(), null, It.IsAny<CancellationToken>()))
             .Returns((string? parent, string? _, string? usage, string? _, CancellationToken _) =>
                 Enumerate(rows.Where(row => row.Parent == parent && row.Usage == usage)));
        var http = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        http.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient());
        var cache = new Mock<ICacheProvider>(MockBehavior.Strict);
        if (cached is not null) {
            cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(System.Text.Encoding.UTF8.GetBytes(cached));
        }
        var clock = new Mock<TimeProvider>(MockBehavior.Strict);
        clock.Setup(t => t.GetUtcNow()).Returns(now ?? Now);
        var security = new SchemataSecurityOptions();
        if (retention is { } interval) security.RetiredKeyRetention = interval;
        var handler = new JwksHandler<SchemataSecurity>(store.Object, http.Object,
            cache.Object, Options.Create(security),
            Options.Create(new SchemataAuthorizationOptions { Issuer = Issuer }), clock.Object);

        var result = await handler.ExecuteAsync();
        return JsonDocument.Parse(JsonSerializer.Serialize(result.Data, WireOptions));
    }

    private static async IAsyncEnumerable<SchemataSecurity> Enumerate(IEnumerable<SchemataSecurity> rows) {
        await Task.CompletedTask;
        foreach (var row in rows) yield return row;
    }

    private static (string?, string?)[] PublicKeys(JsonDocument set) => set.RootElement.GetProperty("keys").EnumerateArray()
        .Select(key => (key.GetProperty("kid").GetString(), key.GetProperty("use").GetString()))
        .OrderBy(key => key.Item1, StringComparer.Ordinal).ToArray();

    private static string[] MemberNames(JsonElement entry) =>
        entry.EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal).ToArray();
}
