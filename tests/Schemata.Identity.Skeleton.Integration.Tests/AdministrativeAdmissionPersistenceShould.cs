using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Integration.Tests.Fixtures;
using Schemata.Identity.Skeleton.Managers;
using Xunit;

namespace Schemata.Identity.Skeleton.Integration.Tests;

public sealed class AdministrativeAdmissionPersistenceShould
{
    [Fact]
    public async Task Reactivation_Persists_Lockout_And_Rotates_Only_Changed_State() {
        await using var database = new IdentityDatabase(linq: false);
        using var scope = database.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
        var user = new SchemataUser {
            Uid = Guid.NewGuid(), Name = "inactive-user", CanonicalName = "users/inactive-user",
            UserName = "inactive-user", LockoutEnabled = true,
        };
        Assert.True((await users.CreateAsync(user, "Valid-Pass123!")).Succeeded);
        var uid = user.Uid;
        Assert.True(await users.IsAdministrativelyActiveAsync(user));
        var lockoutEnd = DateTimeOffset.MaxValue.AddDays(-1);
        user.LockoutEnd = lockoutEnd;
        Assert.True((await users.UpdateAsync(user)).Succeeded);
        var originalStamp = user.SecurityStamp;

        Assert.True((await users.SetAdministrativeActiveAsync(user, false)).Succeeded);
        var inactive = await ReloadAsync(database, uid);
        Assert.False(inactive.AdministrativelyActive);
        Assert.Equal(lockoutEnd, inactive.LockoutEnd);
        Assert.NotEqual(originalStamp, inactive.SecurityStamp);

        Assert.True((await users.SetAdministrativeActiveAsync(user, true)).Succeeded);
        var reactivated = await ReloadAsync(database, uid);
        Assert.True(reactivated.AdministrativelyActive);
        Assert.Equal(lockoutEnd, reactivated.LockoutEnd);
        Assert.NotEqual(inactive.SecurityStamp, reactivated.SecurityStamp);
        Assert.True(await users.IsLockedOutAsync(reactivated));

        Assert.True((await users.SetAdministrativeActiveAsync(user, true)).Succeeded);
        var unchanged = await ReloadAsync(database, uid);
        Assert.True(unchanged.AdministrativelyActive);
        Assert.Equal(reactivated.SecurityStamp, unchanged.SecurityStamp);
        Assert.Equal(lockoutEnd, unchanged.LockoutEnd);
    }

    private static async Task<SchemataUser> ReloadAsync(IdentityDatabase database, Guid uid) {
        using var scope = database.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
        var user = await store.FindByIdAsync(uid.ToString(), CancellationToken.None);
        Assert.NotNull(user);
        Assert.Equal(uid, user.Uid);
        return user;
    }
}
