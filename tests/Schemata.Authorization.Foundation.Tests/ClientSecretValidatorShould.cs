using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Services;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class ClientSecretValidatorShould
{
    private static SchemataSecurity PasswordRow(string clientId, string value) {
        return new() {
            Parent    = $"applications/{clientId}",
            Kind      = SecurityConstants.Kinds.Password,
            Usage     = SecurityConstants.Usages.Authentication,
            Algorithm = SecurityConstants.Algorithms.Pbkdf2,
            Status    = SecurityConstants.Statuses.Valid,
            Value     = value,
        };
    }

    private static Mock<ISecurityStore<SchemataSecurity>> StoreWith(params SchemataSecurity[] rows) {
        var store = new Mock<ISecurityStore<SchemataSecurity>>();
        store
            .Setup(s => s.ListByParentAsync(
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Returns(Enumerate(rows));
        return store;
    }

    private static async IAsyncEnumerable<SchemataSecurity> Enumerate(params SchemataSecurity[] rows) {
        foreach (var row in rows) {
            yield return row;
        }
    }

    [Theory]
    [InlineData("wrong", false)]
    [InlineData("old-secret", true)]
    public async Task Reject_A_Secret_That_Does_Not_Match_The_Newest_Row(string presented, bool olderMatches) {
        var newest = PasswordRow("my-client", "new-hash");
        var older = PasswordRow("my-client", "old-hash");
        var securities = StoreWith(newest, older);
        var verifier = new Mock<ISecretVerifier>();
        verifier.Setup(v => v.VerifyAsync(newest, presented, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        verifier.Setup(v => v.VerifyAsync(older, presented, It.IsAny<CancellationToken>())).ReturnsAsync(olderMatches);

        var ex = await Assert.ThrowsAsync<OAuthException>(
            () => ClientSecretValidator.ValidateAsync(
                securities.Object, verifier.Object,
                new() { ClientId = "my-client", CanonicalName = "applications/my-client" }, presented, default));

        Assert.Equal(OAuthErrors.InvalidClient, ex.Status);
        verifier.Verify(v => v.VerifyAsync(newest, presented, It.IsAny<CancellationToken>()), Times.Once);
        verifier.Verify(v => v.VerifyAsync(older, presented, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Verify_Only_The_Newest_Valid_Authentication_Password_Row() {
        var newest = PasswordRow("my-client", "new-hash");
        var older = PasswordRow("my-client", "old-hash");
        var securities = StoreWith(newest, older);
        var verifier = new Mock<ISecretVerifier>(MockBehavior.Strict);
        verifier.Setup(v => v.VerifyAsync(newest, "my-secret", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        await ClientSecretValidator.ValidateAsync(
            securities.Object, verifier.Object,
            new() { ClientId = "my-client", CanonicalName = "applications/my-client" }, "my-secret", default);

        securities.Verify(
            s => s.ListByParentAsync(
                "applications/my-client",
                SecurityConstants.Kinds.Password,
                SecurityConstants.Usages.Authentication,
                SecurityConstants.Statuses.Valid,
                It.IsAny<CancellationToken>()),
            Times.Once);
        verifier.Verify(v => v.VerifyAsync(newest, "my-secret", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Reject_When_No_Valid_Password_Row_Exists() {
        var securities = StoreWith();
        var verifier   = new Mock<ISecretVerifier>();

        var ex = await Assert.ThrowsAsync<OAuthException>(
            () => ClientSecretValidator.ValidateAsync(
                securities.Object, verifier.Object,
                new() { ClientId = "my-client", CanonicalName = "applications/my-client" }, "my-secret", default));

        Assert.Equal(OAuthErrors.InvalidClient, ex.Status);
    }

    [Fact]
    public async Task Reject_A_Missing_Secret_For_Confidential_Clients() {
        var securities = new Mock<ISecurityStore<SchemataSecurity>>();

        var ex = await Assert.ThrowsAsync<OAuthException>(
            () => ClientSecretValidator.ValidateAsync(
                securities.Object, new Mock<ISecretVerifier>().Object,
                new() {}, null, default));

        Assert.Equal(OAuthErrors.InvalidClient, ex.Status);
        securities.Verify(
            s => s.ListByParentAsync(
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Accept_A_Public_Client_Without_Secret() {
        var securities = new Mock<ISecurityStore<SchemataSecurity>>();

        await ClientSecretValidator.ValidateAsync(
            securities.Object, new Mock<ISecretVerifier>().Object,
            new() { ApplicationType = ApplicationTypes.Native }, null, default);

        securities.Verify(
            s => s.ListByParentAsync(
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
