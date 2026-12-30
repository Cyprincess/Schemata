using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Security.Foundation;
using Schemata.Authorization.Tests;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class TokenServiceShould
{
    private const string Issuer = "https://as.example";
    private static readonly DateTimeOffset Now = new(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static TokenService<SchemataSecurity> CreateService(bool withEncryption) {
        var options = new SchemataAuthorizationOptions { Issuer = Issuer };
        return TestSecurityKeys.CreateTokenService(options, encryption: withEncryption, time: new FakeTimeProvider(Now));
    }

    [Fact]
    public async Task Discover_All_Usable_Active_Signing_Algorithms_Without_Retired_Keys() {
        var store = new TestSecurityStore();
        TestSecurityKeys.AddSigningRow(store, Issuer);
        TestSecurityKeys.AddSigningRow(store, Issuer, SecurityConstants.Algorithms.P256);
        TestSecurityKeys.AddSigningRow(store, Issuer, SecurityConstants.Algorithms.P384).Status = SecurityConstants.Statuses.Retired;
        var service = CreateTokenService(store);
        Assert.Equal(new[] { SigningAlgorithms.EcdsaSha256, SigningAlgorithms.RsaSha256 },
            (await service.GetSigningAlgorithmsAsync(default)).OrderBy(value => value));
    }

    [Fact]
    public async Task Reject_Discovery_Of_An_Active_Key_Without_Signing_Material() {
        var store = new TestSecurityStore();
        TestSecurityKeys.AddSigningRow(store, Issuer).Value = null;
        var service = CreateTokenService(store);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetSigningAlgorithmsAsync(default));
    }

    [Theory]
    [InlineData(null, -60, -600, true)]
    [InlineData(null, -61, -600, false)]
    [InlineData(0, 0, -600, true)]
    [InlineData(0, -1, -600, false)]
    [InlineData(120, -120, -600, true)]
    [InlineData(120, -121, -600, false)]
    [InlineData(0, 600, 0, true)]
    [InlineData(0, 600, 1, false)]
    [InlineData(120, 600, 120, true)]
    [InlineData(120, 600, 121, false)]
    public async Task Validate_Lifetime_Using_Injected_Clock_And_Configured_Skew(int? skew, int expiry, int notBefore, bool valid) {
        var now = Now;
        var options = new SchemataAuthorizationOptions { Issuer = Issuer };
        if (skew is { } seconds) options.TokenValidationClockSkew = TimeSpan.FromSeconds(seconds);
        var service = TestSecurityKeys.CreateTokenService(options, time: new FakeTimeProvider(now));
        await using var signing = await service.BeginSigningAsync();
        var token = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor {
            Issuer = Issuer,
            Subject = new ClaimsIdentity([new Claim("sub", "users/clock")]),
            SigningCredentials = signing.Signing,
            Expires = now.AddSeconds(expiry).UtcDateTime,
            NotBefore = now.AddSeconds(notBefore).UtcDateTime,
        });
        var principal = await service.Validate(token);
        if (valid) Assert.Equal("users/clock", principal?.FindFirst("sub")?.Value);
        else Assert.Null(principal);
        Assert.Equal("users/clock", (await service.Validate(token, lifetime: false))?.FindFirst("sub")?.Value);
    }

    [Fact]
    public async Task Stamp_The_Access_Token_Type_Header() {
        var jwt = await IssueAsync(CreateService(false), [], TimeSpan.FromHours(1), typ: "at+jwt");

        var token = new JsonWebTokenHandler().ReadJsonWebToken(jwt);
        Assert.Equal("at+jwt", token.Typ);
    }
    [Fact]
    public async Task Stamp_The_Inner_Type_And_Outer_Cty_For_Nested_Access_Tokens() {
        var service = CreateService(true);
        var jwe = await IssueAsync(service, [new("sub", "users/nested")], TimeSpan.FromHours(1), encrypt: true, typ: "at+jwt");

        Assert.Equal("JWT", new JsonWebTokenHandler().ReadJsonWebToken(jwe).Cty);
        var (principal, profile, _, _) = await service.ValidateTokenAsync(jwe, null, lifetime: true);
        Assert.Equal("at+jwt", profile);
        Assert.Equal("users/nested", principal?.FindFirst("sub")?.Value);
    }
    [Fact]
    public async Task Stamp_The_Logout_Token_Type_Header() {
        var jwt = await IssueAsync(CreateService(false),
            [new("sub", "user-1")], TimeSpan.FromMinutes(2), typ: "logout+jwt");

        Assert.Equal("logout+jwt", new JsonWebTokenHandler().ReadJsonWebToken(jwt).Typ);
    }

    [Fact]
    public async Task Rotate_To_The_Newest_Valid_Row_And_Validate_Tokens_Signed_By_Any_Row() {
        var store = new TestSecurityStore();
        var older = TestSecurityKeys.AddSigningRow(store, Issuer);
        var newer = TestSecurityKeys.AddSigningRow(store, Issuer);
        older.CreateTime = Now.AddMinutes(-1).UtcDateTime;
        newer.CreateTime = Now.UtcDateTime;
        var service = CreateTokenService(store);

        var jwt       = await IssueAsync(service, [], TimeSpan.FromMinutes(5));
        var token     = new JsonWebTokenHandler().ReadJsonWebToken(jwt);
        var principal = await service.Validate(jwt);

        Assert.Equal(newer.Kid, token.Kid);
        Assert.NotNull(principal);

        // The rotation half of the contract: a token signed directly by the older
        // (still valid) row's key must validate through the same service.
        Assert.NotNull(await service.Validate(SignWithRow(older)));
    }

    [Fact]
    public async Task Still_Validate_Tokens_Signed_By_Retired_Rows() {
        var store = new TestSecurityStore();
        var retired = TestSecurityKeys.AddSigningRow(store, Issuer);
        retired.Status     = SecurityConstants.Statuses.Retired;
        retired.CreateTime = Now.AddMinutes(-1).UtcDateTime;
        var valid = TestSecurityKeys.AddSigningRow(store, Issuer);
        valid.CreateTime = Now.UtcDateTime;
        var service = CreateTokenService(store);

        var token = new JsonWebTokenHandler().ReadJsonWebToken(await IssueAsync(service, [], TimeSpan.FromMinutes(5)));

        Assert.Equal(valid.Kid, token.Kid);
        Assert.NotNull(await service.Validate(SignWithRow(retired)));
    }

    [Fact]
    public async Task Reject_A_Multi_Row_Set_Where_Any_Row_Lacks_A_Key_Id() {
        var store = new TestSecurityStore();
        TestSecurityKeys.AddSigningRow(store, Issuer);
        var blank = TestSecurityKeys.AddSigningRow(store, Issuer);
        blank.Kid = null;
        var service = CreateTokenService(store);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => IssueAsync(service, [], TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Return_Claims_That_Survive_Validation_Key_Disposal() {
        var service = CreateService(false);
        var jwt     = await IssueAsync(service,
            [new("sub", "user-1"), new("Sub", "user-2")], TimeSpan.FromMinutes(5));

        var principal = await service.Validate(jwt);

        // Validation disposes the resolved keys before returning; the detached identity
        // keeps every claim with its exact case-sensitive type.
        Assert.NotNull(principal);
        Assert.Equal("user-1", principal.FindFirst("sub")?.Value);
        Assert.Equal("user-2", principal.FindFirst("Sub")?.Value);
    }

    [Fact]
    public async Task Return_Detached_Metadata_For_Nested_Tokens_After_Key_Disposal() {
        var service = CreateService(true);
        var accessJwe = await IssueAsync(service,
            [new("sub", "user-1")], TimeSpan.FromHours(1), encrypt: true, typ: "at+jwt");

        // The inner typ is read from detached metadata; the verified token that retained
        // the disposed keys is no longer handed out.
        var principal = await service.ValidateAccessToken(accessJwe);

        Assert.NotNull(principal);
        Assert.Equal("user-1", principal.FindFirst("sub")?.Value);

        var (rejected, rejectedExpires) = await service.ValidateForLogout(accessJwe);
        Assert.Null(rejected);
        Assert.Null(rejectedExpires);

        var idJwe = await IssueAsync(service,
            [new("sub", "user-1"), new(Claims.TokenUse, "id_token")], TimeSpan.FromHours(1), encrypt: true);
        var (idPrincipal, expires) = await service.ValidateForLogout(idJwe);
        Assert.Equal("user-1", idPrincipal?.FindFirst("sub")?.Value);
        Assert.Equal(Now.AddHours(1), expires);
    }

    [Theory]
    [InlineData("at+jwt", "id_token")]
    [InlineData("application/at+jwt", "id_token")]
    [InlineData(null, "access_token")]
    [InlineData(null, null)]
    public async Task ValidateForLogout_Rejects_Non_Id_Tokens(string? typ, string? tokenUse) {
        var service = CreateService(false);
        var claims = new List<Claim> { new("sub", "user-1") };
        if (tokenUse is not null) {
            claims.Add(new(Claims.TokenUse, tokenUse));
        }

        var token = await IssueAsync(service, claims, TimeSpan.FromHours(1), typ: typ);
        var (principal, expires) = await service.ValidateForLogout(token);

        Assert.Null(principal);
        Assert.Null(expires);
    }

    [Fact]
    public async Task Reject_Issuance_When_No_Valid_Signing_Row_Exists() {
        var service = CreateTokenService(new());

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => IssueAsync(service, [], TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Decrypt_Retired_Key_Tokens_While_Issuing_With_Current_Key() {
        var store = new TestSecurityStore();
        TestSecurityKeys.AddSigningRow(store, Issuer);
        var old = TestSecurityKeys.AddEncryptionRow(store, Issuer);
        var service = CreateTokenService(store);
        var original = await IssueAsync(service, [new("sub", "user-1")], TimeSpan.FromMinutes(5), encrypt: true);
        old.Status = SecurityConstants.Statuses.Retired;
        var current = TestSecurityKeys.AddEncryptionRow(store, Issuer);
        var successor = await IssueAsync(service, [new("sub", "user-1")], TimeSpan.FromMinutes(5), encrypt: true);

        Assert.Equal("user-1", (await service.Validate(original))?.FindFirst("sub")?.Value);
        Assert.Equal(current.Kid, new JsonWebToken(successor).Kid);
        old.Status = SecurityConstants.Statuses.Revoked;
        Assert.Null(await service.Validate(original));
        Assert.Equal("user-1", (await service.Validate(successor))?.FindFirst("sub")?.Value);
    }

    [Fact]
    public async Task Trust_Only_Active_And_Retained_Signing_Keys() {
        var now = Now;
        var store = new TestSecurityStore();
        var active = TestSecurityKeys.AddSigningRow(store, Issuer);
        var retained = TestSecurityKeys.AddSigningRow(store, Issuer);
        retained.Status = SecurityConstants.Statuses.Retired;
        retained.RetirementTime = now.AddMinutes(-30).UtcDateTime;
        var expired = TestSecurityKeys.AddSigningRow(store, Issuer);
        expired.Status = SecurityConstants.Statuses.Retired;
        expired.RetirementTime = now.AddHours(-2).UtcDateTime;
        var revoked = TestSecurityKeys.AddSigningRow(store, Issuer);
        revoked.Status = SecurityConstants.Statuses.Revoked;
        var staged = TestSecurityKeys.AddSigningRow(store, Issuer);
        staged.Status = SecurityConstants.Statuses.Staged;
        staged.CreateTime = now.AddDays(1).UtcDateTime;
        var service = new TokenService<SchemataSecurity>(
            store,
            TestSecurityKeys.Uncached,
            Options.Create(new SchemataSecurityOptions { RetiredKeyRetention = TimeSpan.FromHours(1) }),
            Options.Create(new SchemataAuthorizationOptions { Issuer = Issuer }),
            new FakeTimeProvider(now));

        await using var signing = await service.BeginSigningAsync();
        var current = service.CreateToken(signing, signing.Signing, [], now, now.AddMinutes(5));

        Assert.Equal(active.Kid, new JsonWebToken(current).Kid);
        Assert.NotNull(await service.Validate(SignWithRow(retained)));
        Assert.Null(await service.Validate(SignWithRow(expired)));
        Assert.Null(await service.Validate(SignWithRow(revoked)));
        Assert.Null(await service.Validate(SignWithRow(staged)));
    }

    [Fact]
    public async Task Refuse_Staged_Key_As_The_Only_Signing_Key() {
        var store = new TestSecurityStore();
        TestSecurityKeys.AddSigningRow(store, Issuer).Status = SecurityConstants.Statuses.Staged;
        var service = CreateTokenService(store);

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.BeginSigningAsync());
    }

    [Fact]
    public async Task Honor_Retention_And_Revocation_For_Encryption_Keys() {
        var now = Now;
        var store = new TestSecurityStore();
        TestSecurityKeys.AddSigningRow(store, Issuer);
        var previous = TestSecurityKeys.AddEncryptionRow(store, Issuer);
        var service = new TokenService<SchemataSecurity>(
            store,
            TestSecurityKeys.Uncached,
            Options.Create(new SchemataSecurityOptions { RetiredKeyRetention = TimeSpan.FromHours(1) }),
            Options.Create(new SchemataAuthorizationOptions { Issuer = Issuer }),
            new FakeTimeProvider(now));
        var original = await IssueAsync(service, [new("sub", "users/rotation")], TimeSpan.FromMinutes(5), encrypt: true);
        previous.Status = SecurityConstants.Statuses.Retired;
        previous.RetirementTime = now.AddHours(-2).UtcDateTime;
        var staged = TestSecurityKeys.AddEncryptionRow(store, Issuer);
        staged.Status = SecurityConstants.Statuses.Staged;
        staged.CreateTime = now.AddDays(1).UtcDateTime;
        var current = TestSecurityKeys.AddEncryptionRow(store, Issuer);

        var successor = await IssueAsync(service, [new("sub", "users/rotation")], TimeSpan.FromMinutes(5), encrypt: true);

        Assert.Equal(current.Kid, new JsonWebToken(successor).Kid);
        Assert.Null(await service.Validate(original));
        previous.RetirementTime = now.AddMinutes(-30).UtcDateTime;
        Assert.Equal("users/rotation", (await service.Validate(original))?.FindFirst("sub")?.Value);
        previous.Status = SecurityConstants.Statuses.Revoked;
        Assert.Null(await service.Validate(original));
        Assert.Equal("users/rotation", (await service.Validate(successor))?.FindFirst("sub")?.Value);
    }

    private static async Task<string> IssueAsync(
        TokenService<SchemataSecurity> service, IEnumerable<Claim> claims, TimeSpan lifetime,
        bool encrypt = false, string? typ = null) {
        await using var signing = await service.BeginSigningAsync();
        return service.CreateToken(signing, signing.Signing, claims, Now, Now + lifetime, encrypt, typ);
    }

    private static TokenService<SchemataSecurity> CreateTokenService(TestSecurityStore store) {
        return new(
            store,
            TestSecurityKeys.Uncached,
            Options.Create(new SchemataSecurityOptions()),
            Options.Create(new SchemataAuthorizationOptions { Issuer = Issuer }),
            new FakeTimeProvider(Now));
    }

    private static string SignWithRow(SchemataSecurity row) {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(row.Value);

        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor {
            Issuer             = Issuer,
            IssuedAt           = Now.UtcDateTime,
            NotBefore          = Now.UtcDateTime,
            Expires            = Now.AddMinutes(5).UtcDateTime,
            SigningCredentials = new(new RsaSecurityKey(rsa), SigningAlgorithms.RsaSha256),
        });
    }
}
