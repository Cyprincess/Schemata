#nullable enable

using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Security.Skeleton;
using Schemata.Authorization.Tests;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public sealed class KeyRotationTokenShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Validate_A_Still_Live_Refresh_Payload_With_Only_Retained_Keys(bool encrypted) {
        const string issuer = "https://as.example";
        var now = new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var options = new SchemataAuthorizationOptions { Issuer = issuer };
        var store = new TestSecurityStore();
        var signer = TestSecurityKeys.AddSigningRow(store, issuer);
        var recipient = encrypted ? TestSecurityKeys.AddEncryptionRow(store, issuer) : null;
        var service = TestSecurityKeys.CreateTokenService(options, store, time: clock, seed: false);
        string token;
        await using (var signing = await service.BeginSigningAsync()) {
            token = service.CreateToken(signing, signing.Signing, [new Claim("sub", "users/alice")],
                now, now + options.RefreshTokenLifetime, encrypt: encrypted);
        }

        signer.Status = SecurityConstants.Statuses.Retired;
        signer.RetirementTime = now.UtcDateTime;
        if (recipient is not null) {
            recipient.Status = SecurityConstants.Statuses.Retired;
            recipient.RetirementTime = now.UtcDateTime;
        }

        clock.Advance(TimeSpan.FromDays(13));
        var verified = await service.Validate(token);
        Assert.Equal("users/alice", verified?.FindFirst("sub")?.Value);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await service.BeginSigningAsync());

        clock.Advance(TimeSpan.FromDays(1));
        Assert.Null(await service.Validate(token, lifetime: false));
    }

    [Fact]
    public async Task Reject_A_Revoked_Key_Without_Losing_Another_Retained_Signature() {
        const string issuer = "https://as.example";
        var now = new DateTimeOffset(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var store = new TestSecurityStore();
        var service = TestSecurityKeys.CreateTokenService(new() { Issuer = issuer }, store,
            time: new FakeTimeProvider(now), seed: false);
        var first = TestSecurityKeys.AddSigningRow(store, issuer);
        string firstToken;
        await using (var signing = await service.BeginSigningAsync()) {
            firstToken = service.CreateToken(signing, signing.Signing, [new Claim("sub", "users/alice")], now, now.AddHours(1));
        }
        first.Status = SecurityConstants.Statuses.Retired;
        first.RetirementTime = now.UtcDateTime;
        var second = TestSecurityKeys.AddSigningRow(store, issuer);
        string secondToken;
        await using (var signing = await service.BeginSigningAsync()) {
            secondToken = service.CreateToken(signing, signing.Signing, [new Claim("sub", "users/bob")], now, now.AddHours(1));
        }
        second.Status = SecurityConstants.Statuses.Retired;
        second.RetirementTime = now.UtcDateTime;

        first.Status = SecurityConstants.Statuses.Revoked;

        Assert.Null(await service.Validate(firstToken));
        var retained = await service.Validate(secondToken);
        Assert.Equal("users/bob", retained?.FindFirst("sub")?.Value);
    }
}
