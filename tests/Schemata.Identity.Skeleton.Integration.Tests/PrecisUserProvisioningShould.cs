using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Integration.Tests.Fixtures;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Services;
using Xunit;

namespace Schemata.Identity.Skeleton.Integration.Tests;

public sealed class PrecisUserProvisioningShould
{
    [Theory]
    [InlineData("é", null)]
    [InlineData("αβγ", nameof(IdentityErrorDescriber.DuplicateUserName))]
    [InlineData("ΑΒΓ", nameof(IdentityErrorDescriber.DuplicateUserName))]
    [InlineData("a·b", nameof(IdentityErrorDescriber.InvalidUserName))]
    public async Task Provisioning_Applies_The_Precis_Username_Policy(string userName, string? expectedError) {
        await using var database = Database();
        var existing = new SchemataUser { Name = "existing", CanonicalName = "users/existing", UserName = "αβγ" };
        using (var seed = database.Services.CreateScope()) {
            var users = seed.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            Assert.True((await users.CreateAsync(existing)).Succeeded);
        }

        await AssertProvisioningAsync(database, userName, expectedError);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Provisioning_Rejects_Blank_Usernames(string? userName) {
        await using var database = Database();

        await AssertProvisioningAsync(database, userName, nameof(IdentityErrorDescriber.InvalidUserName));
    }

    private static IdentityDatabase Database() => new(linq: false, configure: services => {
        services.AddSingleton<ILookupNormalizer, UsernameCaseMappedNormalizer>();
        services.AddScoped<IUserValidator<SchemataUser>, PrecisUserValidator<SchemataUser>>();
    });

    private static async Task AssertProvisioningAsync(IdentityDatabase database, string? userName, string? expectedError) {
        var uid = Guid.NewGuid();
        using (var scope = database.Services.CreateScope()) {
            var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var user = new SchemataUser { Uid = uid, Name = "candidate", CanonicalName = "users/candidate", UserName = userName };
            var result = await users.CreateAsync(user);
            if (expectedError is null) {
                Assert.True(result.Succeeded);
            } else {
                Assert.False(result.Succeeded);
                Assert.Equal(expectedError, Assert.Single(result.Errors).Code);
            }
        }

        using var read = database.Services.CreateScope();
        var store = read.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
        var persisted = await store.FindByIdAsync(uid.ToString(), CancellationToken.None);
        if (expectedError is null) {
            Assert.NotNull(persisted);
            Assert.Equal(userName, persisted.UserName);
            Assert.Equal("é", persisted.NormalizedUserName);
        } else {
            Assert.Null(persisted);
        }
    }
}
