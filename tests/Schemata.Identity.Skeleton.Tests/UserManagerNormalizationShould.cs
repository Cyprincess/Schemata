using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Identity.Skeleton.Advisors;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Services;
using Schemata.Identity.Skeleton.Stores;
using Xunit;

namespace Schemata.Identity.Skeleton.Tests;

[Trait("Layer", "Unit")]
public sealed class UserManagerNormalizationShould
{
    [Fact]
    public async Task Create_Normalizes_Final_Fields_Before_Transactional_Uniqueness() {
        var store = new Mock<IUserStore<SchemataUser>>();
        var provisioning = store.As<IUserProvisioningStore<SchemataUser>>();
        var transaction = new Mock<IUnitOfWork>();
        var advised = false;
        provisioning.Setup(value => value.CreateAsync(It.IsAny<SchemataUser>(), transaction.Object, It.IsAny<CancellationToken>()))
                    .Callback(() => Assert.True(advised))
                    .ReturnsAsync(IdentityResult.Success);
        var advisor = new Mock<IIdentityAliasUniquenessAdvisor<SchemataUser>>();
        advisor.SetupGet(value => value.Order).Returns(10);
        advisor.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), Operations.Create, It.IsAny<SchemataUser>(),
                   transaction.Object, It.IsAny<CancellationToken>()))
               .Callback((AdviceContext _, Operations _, SchemataUser user, IUnitOfWork _,
                   CancellationToken _) => {
                   Assert.Equal("name:FinalUser", user.NormalizedUserName);
                   Assert.Equal("email:final@example.com", user.NormalizedEmail);
                   Assert.Equal("phone:+15550001111", user.PhoneNumber);
                   advised = true;
               })
               .ReturnsAsync(AdviseResult.Continue);
        using var manager = Manager(store.Object, [advisor.Object], out var name, out var email, out var phone);
        var user = new SchemataUser { UserName = "FinalUser", Email = "final@example.com", PhoneNumber = "+15550001111" };

        var result = await manager.CreateAsync(user, transaction.Object);

        Assert.True(result.Succeeded);
        name.Verify(value => value.NormalizeName("FinalUser"), Times.Once);
        email.Verify(value => value.NormalizeEmail("final@example.com"), Times.Once);
        phone.Verify(value => value.NormalizePhoneNumber("+15550001111"), Times.Once);
        advisor.Verify(value => value.AdviseAsync(It.IsAny<AdviceContext>(), Operations.Create, user,
            transaction.Object, It.IsAny<CancellationToken>()), Times.Once);
        provisioning.Verify(value => value.CreateAsync(user, transaction.Object, It.IsAny<CancellationToken>()), Times.Once);
        transaction.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Standard_Update_Stages_And_Commits_In_One_Owned_Transaction() {
        var store = new Mock<IUserStore<SchemataUser>>();
        var provisioning = store.As<IUserProvisioningStore<SchemataUser>>();
        var transaction = new Mock<IUnitOfWork>();
        provisioning.Setup(value => value.BeginProvisioning()).Returns(transaction.Object);
        provisioning.Setup(value => value.UpdateAsync(It.IsAny<SchemataUser>(), transaction.Object, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(IdentityResult.Success);
        using var manager = Manager(store.Object, [], out _, out _, out _);
        var user = new SchemataUser { UserName = "FinalUser", Email = "final@example.com", PhoneNumber = "+15550001111" };

        var result = await manager.UpdateAsync(user);

        Assert.True(result.Succeeded);
        provisioning.Verify(value => value.BeginProvisioning(), Times.Once);
        provisioning.Verify(value => value.UpdateAsync(user, transaction.Object, It.IsAny<CancellationToken>()), Times.Once);
        transaction.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
        transaction.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Theory]
    [InlineData("canonical-phone-1", "canonical-phone-1")]
    [InlineData("+15550002222", "phone:+15550002222")]
    [InlineData(null, null)]
    public async Task Updates_Preserve_Stored_Phone_Keys_And_Normalize_New_Input(string? phoneNumber, string? expected) {
        var store = new Mock<IUserStore<SchemataUser>>();
        var provisioning = store.As<IUserProvisioningStore<SchemataUser>>();
        var transaction = new Mock<IUnitOfWork>();
        var user = new SchemataUser { Uid = new Guid("ec793a92-f77c-4f4e-9041-9335c1c8bd01"), UserName = "FinalUser", PhoneNumber = phoneNumber };
        provisioning.Setup(value => value.GetPersistedPhoneNumberAsync(user.Uid, transaction.Object, It.IsAny<CancellationToken>()))
                    .ReturnsAsync("canonical-phone-1");
        string? staged = null;
        provisioning.Setup(value => value.UpdateAsync(user, transaction.Object, It.IsAny<CancellationToken>()))
                    .Callback(() => staged = user.PhoneNumber)
                    .ReturnsAsync(IdentityResult.Success);
        using var manager = Manager(store.Object, [], out _, out _, out _);

        Assert.True((await manager.UpdateAsync(user, transaction.Object)).Succeeded);
        Assert.Equal(expected, staged);
    }

    [Fact]
    public async Task Raw_Lookups_Find_Accounts_Using_The_Field_Specific_Comparison_Keys() {
        var store = new Mock<IUserStore<SchemataUser>>();
        var named = new SchemataUser { UserName = "RawUser" };
        var emailed = new SchemataUser { Email = "raw@example.com" };
        var phoned = new SchemataUser { PhoneNumber = "phone:+15550001111" };
        store.Setup(value => value.FindByNameAsync("name:RawUser", It.IsAny<CancellationToken>()))
             .ReturnsAsync(named);
        store.As<IUserEmailStore<SchemataUser>>()
             .Setup(value => value.FindByEmailAsync("email:raw@example.com", It.IsAny<CancellationToken>()))
             .ReturnsAsync(emailed);
        store.As<IUserPhoneStore<SchemataUser>>()
             .Setup(value => value.FindByPhoneAsync("phone:+15550001111", It.IsAny<CancellationToken>()))
             .ReturnsAsync(phoned);
        using var manager = Manager(store.Object, [], out var name, out _, out _);

        Assert.Same(named, await manager.FindByNameAsync("RawUser"));
        Assert.Same(emailed, await manager.FindByEmailAsync("raw@example.com"));
        Assert.Same(phoned, await manager.FindByPhoneAsync("+15550001111"));
        Assert.Null(await manager.FindByNameAsync("MissingUser"));
        Assert.Null(await manager.FindByEmailAsync("missing@example.com"));
        Assert.Null(await manager.FindByPhoneAsync("+15550002222"));
        store.Verify(value => value.FindByNameAsync("name:RawUser", It.IsAny<CancellationToken>()), Times.Once);
        store.As<IUserEmailStore<SchemataUser>>()
             .Verify(value => value.FindByEmailAsync("email:raw@example.com", It.IsAny<CancellationToken>()), Times.Once);
        store.As<IUserPhoneStore<SchemataUser>>()
             .Verify(value => value.FindByPhoneAsync("phone:+15550001111", It.IsAny<CancellationToken>()), Times.Once);
        name.Verify(value => value.NormalizeEmail(It.IsAny<string?>()), Times.Never);
    }

    [Theory]
    [InlineData(null, null, null, null)]
    [InlineData("final@example.com", "+15550001111", "email:final@example.com", "phone:+15550001111")]
    public async Task Uniqueness_Advisors_Run_In_Order_And_Block_Before_Staging(
        string? email, string? phone, string? emailKey, string? phoneKey
    ) {
        var store = new Mock<IUserStore<SchemataUser>>();
        var provisioning = store.As<IUserProvisioningStore<SchemataUser>>();
        var transaction = new Mock<IUnitOfWork>();
        var sequence = new List<int>();
        var user = new SchemataUser { UserName = "FinalUser", Email = email, PhoneNumber = phone };
        var first = Advisor(1, AdviseResult.Continue, sequence, user, transaction.Object, emailKey, phoneKey);
        var second = Advisor(2, AdviseResult.Block, sequence, user, transaction.Object, emailKey, phoneKey);
        var last = Advisor(3, AdviseResult.Continue, sequence, user, transaction.Object, emailKey, phoneKey);
        using var manager = Manager(store.Object, [last.Object, second.Object, first.Object], out _, out _, out _);

        await Assert.ThrowsAsync<ValidationException>(() => manager.CreateAsync(user, transaction.Object));

        Assert.Equal([1, 2], sequence);
        provisioning.Verify(value => value.CreateAsync(It.IsAny<SchemataUser>(), It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()), Times.Never);
        provisioning.Verify(value => value.BeginProvisioning(), Times.Never);
        transaction.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        last.Verify(value => value.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<Operations>(), It.IsAny<SchemataUser>(),
            It.IsAny<IUnitOfWork>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Mock<IIdentityAliasUniquenessAdvisor<SchemataUser>> Advisor(
        int order,
        AdviseResult result,
        ICollection<int> sequence,
        SchemataUser user,
        IUnitOfWork transaction,
        string? emailKey,
        string? phoneKey
    ) {
        var advisor = new Mock<IIdentityAliasUniquenessAdvisor<SchemataUser>>(MockBehavior.Strict);
        advisor.SetupGet(value => value.Order).Returns(order);
        advisor.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), Operations.Create, user,
                   transaction, It.IsAny<CancellationToken>()))
               .Callback(() => {
                   Assert.Equal("name:FinalUser", user.NormalizedUserName);
                   Assert.Equal(emailKey, user.NormalizedEmail);
                   Assert.Equal(phoneKey, user.PhoneNumber);
                   sequence.Add(order);
               })
               .ReturnsAsync(result);
        return advisor;
    }

    private static SchemataUserManager<SchemataUser> Manager(
        IUserStore<SchemataUser> store,
        IEnumerable<IIdentityAliasUniquenessAdvisor<SchemataUser>> advisors,
        out Mock<ILookupNormalizer> name,
        out Mock<IEmailNormalizer> email,
        out Mock<IPhoneNumberNormalizer> phone
    ) {
        name = new Mock<ILookupNormalizer>();
        name.Setup(value => value.NormalizeName(It.IsAny<string?>())).Returns((string? value) => value is null ? null : $"name:{value}");
        email = new Mock<IEmailNormalizer>();
        email.Setup(value => value.NormalizeEmail(It.IsAny<string>())).Returns((string value) => $"email:{value}");
        phone = new Mock<IPhoneNumberNormalizer>();
        phone.Setup(value => value.NormalizePhoneNumber(It.IsAny<string>())).Returns((string value) => $"phone:{value}");
        var provider = new Mock<IServiceProvider>();
        provider.Setup(value => value.GetService(typeof(IEmailNormalizer))).Returns(email.Object);
        provider.Setup(value => value.GetService(typeof(IPhoneNumberNormalizer))).Returns(phone.Object);
        provider.Setup(value => value.GetService(typeof(IEnumerable<IIdentityAliasUniquenessAdvisor<SchemataUser>>))).Returns(advisors);
        return new SchemataUserManager<SchemataUser>(provider.Object, store, Options.Create(new IdentityOptions()),
            Mock.Of<IPasswordHasher<SchemataUser>>(), [], [], name.Object, new IdentityErrorDescriber(),
            NullLogger<SchemataUserManager<SchemataUser>>.Instance);
    }
}
