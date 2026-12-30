using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Security.Foundation.Services;
using Schemata.Security.Skeleton.Entities;
using Xunit;
using static Schemata.Security.Skeleton.SecurityConstants;

namespace Schemata.Security.Foundation.Tests;

public class SecretVerifierShould
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Password_Operations_Use_The_Declared_Algorithm_And_Pass_The_Stored_Row(bool hashFirst) {
        const string stamp = "test-hash:first";
        var row = new SchemataSecurity { Kind = Kinds.Password, Algorithm = Algorithms.Bcrypt, Key = "first" };
        var other = new SchemataSecurity { Kind = Kinds.Password, Algorithm = Algorithms.Bcrypt, Key = "second", Value = stamp };
        var hasher = new Mock<IPasswordHasher<SchemataSecurity>>(MockBehavior.Strict);
        hasher.Setup(h => h.HashPassword(row, "s3cret")).Returns(stamp);
        hasher.Setup(h => h.VerifyHashedPassword(row, stamp, "s3cret")).Returns(PasswordVerificationResult.Success);
        hasher.Setup(h => h.VerifyHashedPassword(other, stamp, "s3cret")).Returns(PasswordVerificationResult.Failed);
        var services = new Mock<IKeyedServiceProvider>(MockBehavior.Strict);
        services.Setup(sp => sp.GetRequiredKeyedService(typeof(IPasswordHasher<SchemataSecurity>), Algorithms.Bcrypt))
                .Returns(hasher.Object);
        var verifier = new SecretVerifier(services.Object);
        row.Value = hashFirst ? await verifier.HashAsync(row, "s3cret") : stamp;

        Assert.True(await verifier.VerifyAsync(row, "s3cret"));
        Assert.False(await verifier.VerifyAsync(other, "s3cret"));
        hasher.Verify(h => h.HashPassword(row, "s3cret"), Times.Exactly(hashFirst ? 1 : 0));
    }

    [Fact]
    public async Task Reject_A_Row_Without_Presentation_Semantics() {
        var verifier = new SecretVerifier(Mock.Of<IServiceProvider>(MockBehavior.Strict));
        var row = new SchemataSecurity { Kind = Kinds.Jwk, Value = "{}" };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => verifier.VerifyAsync(row, "{}"));
    }

    [Theory]
    [InlineData(Kinds.Password, "", "s3cret")]
    [InlineData(Kinds.Password, "stored-hash", "")]
    [InlineData(Kinds.Secret, "", "plain")]
    public async Task Reject_Blank_Stored_Or_Presented_Material(string kind, string stored, string presented) {
        var verifier = new SecretVerifier(Mock.Of<IServiceProvider>(MockBehavior.Strict));

        Assert.False(await verifier.VerifyAsync(new() { Kind = kind, Value = stored }, presented));
    }

    [Theory]
    [InlineData("plain", true)]
    [InlineData("wrong", false)]
    public async Task Accept_Only_The_Matching_Plaintext_Secret(string presented, bool expected) {
        var verifier = new SecretVerifier(Mock.Of<IServiceProvider>(MockBehavior.Strict));
        var row = new SchemataSecurity { Kind = Kinds.Secret, Value = "plain" };

        Assert.Equal(expected, await verifier.VerifyAsync(row, presented));
    }
}
