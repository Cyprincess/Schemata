using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Stores;
using Xunit;
using UserStore = Schemata.Identity.Skeleton.Stores.SchemataUserStore<Schemata.Identity.Skeleton.Entities.SchemataUser, Schemata.Identity.Skeleton.Entities.SchemataRole, Schemata.Identity.Skeleton.Entities.SchemataUserClaim, Schemata.Identity.Skeleton.Entities.SchemataUserRole, Schemata.Identity.Skeleton.Entities.SchemataUserLogin, Schemata.Identity.Skeleton.Entities.SchemataUserToken, Schemata.Identity.Skeleton.Entities.SchemataRoleClaim>;

namespace Schemata.Identity.Skeleton.Tests;

[Trait("Layer", "Unit")]
public class StoreStagingShould
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Update_Translates_Only_A_Conditional_Write_Conflict(bool role, bool conditional) {
        var type = role ? typeof(SchemataRole) : typeof(SchemataUser);
        var name = role ? "roles/r" : "users/u";
        var failure = conditional
            ? SchemataResourceErrors.ConditionalWriteConflict(type, name)
            : SchemataResourceErrors.Aborted(type, name);
        var userMutation = new Mock<IResourceMutation<SchemataUser>>();
        userMutation.Setup(m => m.UpdateAsync(It.IsAny<SchemataUser>(), It.IsAny<IUnitOfWork>(), Operations.Update, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(failure);
        var roleMutation = new Mock<IResourceMutation<SchemataRole>>();
        roleMutation.Setup(m => m.UpdateAsync(It.IsAny<SchemataRole>(), It.IsAny<IUnitOfWork>(), Operations.Update, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(failure);

        Task<IdentityResult> UpdateAsync() => role
            ? CreateRoleStore(roleMutation).UpdateAsync(new SchemataRole { Name = "r" })
            : CreateUserStore(userMutation).UpdateAsync(new SchemataUser { Name = "u" });

        if (!conditional) {
            Assert.Same(failure, await Assert.ThrowsAsync<AbortedException>(UpdateAsync));
            return;
        }

        var result = await UpdateAsync();
        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors);
        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), error.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_Translates_Concurrency_Into_The_Identity_Error(bool role) {
        var userMutation = new Mock<IResourceMutation<SchemataUser>>();
        userMutation.Setup(m => m.DeleteAsync(It.IsAny<SchemataUser>(), It.IsAny<IUnitOfWork>(), Operations.Delete, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(SchemataResourceErrors.ConditionalWriteConflict(typeof(SchemataUser), "users/u"));
        var roleMutation = new Mock<IResourceMutation<SchemataRole>>();
        roleMutation.Setup(m => m.DeleteAsync(It.IsAny<SchemataRole>(), It.IsAny<IUnitOfWork>(), Operations.Delete, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(SchemataResourceErrors.ConditionalWriteConflict(typeof(SchemataRole), "roles/r"));

        IdentityResult result;
        if (role) {
            result = await CreateRoleStore(roleMutation).DeleteAsync(new SchemataRole { Name = "r" });
        } else {
            result = await CreateUserStore(userMutation).DeleteAsync(new SchemataUser { Name = "u" });
        }

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.Errors);
        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), error.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_Propagates_Non_Concurrency_Failure(bool role) {
        var failure = new InvalidOperationException("boom");
        var userMutation = new Mock<IResourceMutation<SchemataUser>>();
        userMutation.Setup(m => m.CreateAsync(It.IsAny<SchemataUser>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(failure);
        var roleMutation = new Mock<IResourceMutation<SchemataRole>>();
        roleMutation.Setup(m => m.CreateAsync(It.IsAny<SchemataRole>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()))
                    .ThrowsAsync(failure);

        InvalidOperationException thrown;
        if (role) {
            thrown = await Assert.ThrowsAsync<InvalidOperationException>(
                () => CreateRoleStore(roleMutation).CreateAsync(new SchemataRole { Name = "r" }));
        } else {
            thrown = await Assert.ThrowsAsync<InvalidOperationException>(
                () => CreateUserStore(userMutation).CreateAsync(new SchemataUser { Name = "u" }));
        }

        Assert.Same(failure, thrown);
    }

    [Fact]
    public async Task Redeem_Code_Updates_The_Recovery_Row_And_Removes_Only_The_Redeemed_Code() {
        var (store, tokens, entry) = CreateRedeemingStore("alpha;bravo");

        var redeemed = await store.RedeemCodeAsync(new SchemataUser { CanonicalName = "users/u" }, "alpha", CancellationToken.None);

        Assert.True(redeemed);
        Assert.Equal("bravo", entry.Value);
        tokens.Verify(r => r.UpdateAsync(entry, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
    }

    [Fact]
    public async Task Redeem_Code_Returns_False_When_The_Concurrent_Update_Loses_The_Stamp() {
        var (store, _, _) = CreateRedeemingStore("alpha;bravo", lostStamp: true);

        var redeemed = await store.RedeemCodeAsync(new SchemataUser { CanonicalName = "users/u" }, "alpha", CancellationToken.None);

        Assert.False(redeemed);
    }

    [Fact]
    public async Task Redeem_Code_Returns_False_When_The_Recovery_Update_Writes_Nothing() {
        var (store, tokens, entry) = CreateRedeemingStore("alpha;bravo");
        tokens.Setup(r => r.UpdateAsync(entry, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
              .ReturnsAsync(MutationResult.NoWrite);
        var transaction = new Mock<IUnitOfWork>();
        tokens.Setup(r => r.Begin()).Returns(transaction.Object);

        var redeemed = await store.RedeemCodeAsync(new SchemataUser { CanonicalName = "users/u" }, "alpha", CancellationToken.None);

        Assert.False(redeemed);
        transaction.Verify(t => t.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private static (UserStore Store, Mock<IRepository<SchemataUserToken>> Tokens, SchemataUserToken Entry)
        CreateRedeemingStore(string codes, bool lostStamp = false) {
        var entry = new SchemataUserToken { LoginProvider = "store", Name = "codes", Value = codes };
        var tokens = new Mock<IRepository<SchemataUserToken>>();
        var unit = new Mock<IUnitOfWork>();
        tokens.Setup(r => r.Begin()).Returns(unit.Object);
        if (lostStamp) {
            tokens.Setup(r => r.UpdateAsync(entry, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                  .ThrowsAsync(SchemataResourceErrors.ConditionalWriteConflict(typeof(SchemataUserToken), null));
        } else {
            tokens.Setup(r => r.UpdateAsync(entry, It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                  .ReturnsAsync(MutationResult.Applied);
        }

        tokens.Setup(r => r.FindAsync(It.IsAny<object[]>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
              .ReturnsAsync(entry);
        return (CreateUserStore(new Mock<IResourceMutation<SchemataUser>>(), tokens.Object), tokens, entry);
    }

    private static UserStore CreateUserStore(Mock<IResourceMutation<SchemataUser>> mutation, IRepository<SchemataUserToken>? tokens = null) {
        var users = new Mock<IRepository<SchemataUser>>();
        users.Setup(repository => repository.Begin(IsolationLevel.Serializable)).Returns(Mock.Of<IUnitOfWork>());
        var services = new ServiceCollection().AddSingleton(users.Object)
                                              .AddSingleton<ILookupNormalizer>(new UpperInvariantLookupNormalizer())
                                              .BuildServiceProvider();
        return new(
            Mock.Of<IRepository<SchemataUserClaim>>(),
            Mock.Of<IRepository<SchemataUserRole>>(),
            Mock.Of<IRepository<SchemataUserLogin>>(),
            tokens ?? Mock.Of<IRepository<SchemataUserToken>>(),
            mutation.Object,
            services
        );
    }

    private static SchemataRoleStore<SchemataRole, SchemataRoleClaim, SchemataUserRole> CreateRoleStore(Mock<IResourceMutation<SchemataRole>> mutation) {
        var roles = new Mock<IRepository<SchemataRole>>();
        roles.Setup(repository => repository.Begin(IsolationLevel.Serializable)).Returns(Mock.Of<IUnitOfWork>());
        var services = new ServiceCollection().AddSingleton(roles.Object).BuildServiceProvider();
        return new(
            Mock.Of<IRepository<SchemataRoleClaim>>(),
            Mock.Of<IRepository<SchemataUserRole>>(),
            mutation.Object,
            services
        );
    }
}

