using System;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Tests;
using Schemata.Security.Foundation;
using Schemata.Security.Foundation.Services;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public sealed class TokenKeyLeaseShould
{
    private const string Issuer = "https://as.example";

    [Fact]
    public async Task Discovery_Retires_Revoked_Material_Without_Waiting_For_Another_Signing_Operation() {
        using var cache = new SecurityKeyCache();
        var store = new TestSecurityStore();
        var old = TestSecurityKeys.AddSigningRow(store, Issuer);
        var issuer = new TokenService<SchemataSecurity>(store, cache, Options.Create(new SchemataSecurityOptions()),
            Options.Create(new SchemataAuthorizationOptions { Issuer = Issuer }));
        Assert.Equal([SigningAlgorithms.RsaSha256], await issuer.GetSigningAlgorithmsAsync(default));
        await using var borrowed = await issuer.BeginSigningAsync();
        var rsa = Assert.IsAssignableFrom<RSA>(Assert.IsType<RsaSecurityKey>(borrowed.Primary.Key).Rsa);
        TestSecurityKeys.AddSigningRow(store, Issuer, SecurityConstants.Algorithms.P256);
        old.Status = SecurityConstants.Statuses.Revoked;

        Assert.Equal([SigningAlgorithms.EcdsaSha256], await issuer.GetSigningAlgorithmsAsync(default));
        Assert.NotEmpty(rsa.ExportParameters(false).Modulus!);
        await borrowed.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => rsa.ExportParameters(false));
    }

    [Fact]
    public async Task Revocation_Applies_To_New_Operations_Without_Disposing_The_Active_Signer() {
        using var cache = new SecurityKeyCache();
        var store = new TestSecurityStore();
        var old = TestSecurityKeys.AddSigningRow(store, Issuer);
        var now = DateTimeOffset.UtcNow;
        var issuer = new TokenService<SchemataSecurity>(store, cache, Options.Create(new SchemataSecurityOptions()),
            Options.Create(new SchemataAuthorizationOptions { Issuer = Issuer }));
        await using var issued = await issuer.BeginSigningAsync();

        var current = TestSecurityKeys.AddSigningRow(store, Issuer);
        old.Status = SecurityConstants.Statuses.Revoked;
        old.Timestamp = Guid.NewGuid();
        await using var successor = await issuer.BeginSigningAsync();

        var previous = issuer.CreateToken(issued, issued.Primary, [], now, now.AddMinutes(1));
        var next = issuer.CreateToken(successor, successor.Primary, [], now, now.AddMinutes(1));
        Assert.Equal(current.Kid, new JsonWebToken(next).Kid);
        Assert.NotNull(await issuer.Validate(next));
        Assert.Null(await issuer.Validate(previous));
    }
}
