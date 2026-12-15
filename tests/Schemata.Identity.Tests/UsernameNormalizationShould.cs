using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Services;
using Schemata.Identity.Skeleton.Stores;
using Xunit;

namespace Schemata.Identity.Tests;

[Trait("Layer", "Unit")]
public sealed class UsernameNormalizationShould
{
    [Theory]
    [InlineData("Ｆｕｓｓｂａｌｌ", "fussball")]
    [InlineData("Σ", "σ")]
    [InlineData("ς", "ς")]
    [InlineData("fußball", "fußball")]
    [InlineData("e\u0301", "é")]
    [InlineData("Firstname Middlename Lastname", "firstname middlename lastname")]
    [InlineData("l·l", "l·l")]
    [InlineData("\u0375α", "\u0375α")]
    [InlineData("א\u05F3", "א\u05F3")]
    [InlineData("カ・タ", "カ・タ")]
    [InlineData("\u0915\u094D\u200C", "\u0915\u094D\u200C")]
    [InlineData("אב", "אב")]
    [InlineData("\u0130", "i\u0307")]
    public void NormalizeName_Applies_Rfc8265_UsernameCaseMapped(string input, string expected) {
        var normalizer = new UsernameCaseMappedNormalizer();

        Assert.Equal(expected, normalizer.NormalizeName(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" leading")]
    [InlineData("trailing ")]
    [InlineData("two  spaces")]
    [InlineData("henryⅣ")]
    [InlineData("∞")]
    [InlineData("\u0378")]
    [InlineData("a·b")]
    [InlineData("\u200C")]
    [InlineData("aא")]
    [InlineData("אa")]
    [InlineData("\u0661\u06F1")]
    public void NormalizeName_Rejects_Invalid_Usernames(string input) {
        var normalizer = new UsernameCaseMappedNormalizer();

        Assert.Throws<FormatException>(() => normalizer.NormalizeName(input));
    }

    [Fact]
    public void NormalizeName_Does_Not_Apply_Naive_Case_Folding() {
        var normalizer = new UsernameCaseMappedNormalizer();

        Assert.NotEqual(normalizer.NormalizeName("fussball"), normalizer.NormalizeName("fußball"));
        Assert.NotEqual(normalizer.NormalizeName("Σ"), normalizer.NormalizeName("ς"));
    }

    [Fact]
    public async Task PrecisUserValidator_Accepts_And_Deduplicates_Unicode_Usernames_In_Single_Pass() {
        var existing = new SchemataUser { Id = Guid.NewGuid(), UserName = "αβγ", NormalizedUserName = "αβγ" };
        var store = new Mock<IUserStore<SchemataUser>>();
        store.Setup(s => s.GetUserNameAsync(It.IsAny<SchemataUser>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((SchemataUser u, CancellationToken _) => u.UserName);
        store.Setup(s => s.GetUserIdAsync(It.IsAny<SchemataUser>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((SchemataUser u, CancellationToken _) => u.Id.ToString());
        store.Setup(s => s.FindByNameAsync("αβγ", It.IsAny<CancellationToken>()))
             .ReturnsAsync(existing);

        var options = Options.Create(new IdentityOptions());
        var validator = new PrecisUserValidator<SchemataUser>();
        using var manager = new SchemataUserManager<SchemataUser>(
            Mock.Of<IServiceProvider>(), store.Object, options, new PasswordHasher<SchemataUser>(),
            [validator], [], new UsernameCaseMappedNormalizer(), new IdentityErrorDescriber(),
            NullLogger<SchemataUserManager<SchemataUser>>.Instance);

        var otherId = Guid.NewGuid();
        var valid = await validator.ValidateAsync(manager, new SchemataUser { Id = otherId, UserName = "é" });
        Assert.True(valid.Succeeded);

        var duplicate = await validator.ValidateAsync(manager, new SchemataUser { Id = otherId, UserName = "αβγ" });
        Assert.False(duplicate.Succeeded);
        Assert.Equal(nameof(IdentityErrorDescriber.DuplicateUserName), Assert.Single(duplicate.Errors).Code);

        var invalid = await validator.ValidateAsync(manager, new SchemataUser { Id = otherId, UserName = "a·b" });
        Assert.False(invalid.Succeeded);
        Assert.Equal(nameof(IdentityErrorDescriber.InvalidUserName), Assert.Single(invalid.Errors).Code);
    }
}
