using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Identity.Skeleton.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Identity.Skeleton.Entities;
using Xunit;

namespace Schemata.Identity.Skeleton.Integration.Tests;

[Trait("Layer", "Integration")]
public class IdentityAssociationsShould
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_Native_User_Update_Rolls_Back_Membership(bool add) {
        await using var database = new IdentityDatabase(linq: false);
        var user = new SchemataUser { Name = "membership-user", UserName = "membership-user" };
        const string role = "Membership Role";
        using (var scope = database.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            var users = services.GetRequiredService<UserManager<SchemataUser>>();
            Assert.True((await users.CreateAsync(user)).Succeeded);
            Assert.True((await services.GetRequiredService<RoleManager<SchemataRole>>().CreateAsync(
                new SchemataRole { Name = "membership-role", DisplayName = role })).Succeeded);
            if (!add) {
                Assert.True((await users.AddToRoleAsync(user, role)).Succeeded);
            }
        }
        using (var scope = database.Services.CreateScope()) {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<SchemataUser>>();
            users.UserValidators.Add(new RejectUserUpdate());
            var result = add ? await users.AddToRoleAsync(user, role) : await users.RemoveFromRoleAsync(user, role);
            Assert.Contains(result.Errors, error => error.Code == "UserUpdateRejected");
        }

        using var verification = database.Services.CreateScope();
        var manager = verification.ServiceProvider.GetRequiredService<UserManager<SchemataUser>>();
        Assert.Equal(!add, await manager.IsInRoleAsync(user, role));
    }

    private sealed class RejectUserUpdate : IUserValidator<SchemataUser>
    {
        public Task<IdentityResult> ValidateAsync(UserManager<SchemataUser> manager, SchemataUser user) {
            return Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "UserUpdateRejected" }));
        }
    }

    [Fact]
    public async Task Same_User_And_Role_Stores_Read_Current_Detached_Updates() {
        await using var database = new IdentityDatabase(linq: false);
        using var scope = database.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<IRoleStore<SchemataRole>>();
        var user = new SchemataUser { Name = "coherent-user", UserName = "coherent-user", DisplayName = "before" };
        var role = new SchemataRole { Name = "coherent-role", NormalizedName = "COHERENT-ROLE", DisplayName = "before" };
        Assert.True((await users.CreateAsync(user, default)).Succeeded);
        Assert.True((await roles.CreateAsync(role, default)).Succeeded);
        var oldUser = await users.FindByIdAsync(user.Uid.ToString(), default);
        var oldRole = await roles.FindByIdAsync(role.Uid.ToString(), default);
        SchemataUser detachedUser;
        SchemataRole detachedRole;
        using (var reader = database.Services.CreateScope()) {
            detachedUser = (await reader.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>().FindByIdAsync(user.Uid.ToString(), default))!;
            detachedRole = (await reader.ServiceProvider.GetRequiredService<IRoleStore<SchemataRole>>().FindByIdAsync(role.Uid.ToString(), default))!;
        }
        detachedUser.DisplayName = "after";
        detachedRole.DisplayName = "after";
        Assert.True((await users.UpdateAsync(detachedUser, default)).Succeeded);
        Assert.True((await roles.UpdateAsync(detachedRole, default)).Succeeded);
        var currentUser = (await users.FindByIdAsync(user.Uid.ToString(), default))!;
        var currentRole = (await roles.FindByNameAsync("COHERENT-ROLE", default))!;
        Assert.Equal("after", currentUser.DisplayName);
        Assert.Equal("after", currentRole.DisplayName);
        Assert.Equal(detachedUser.Timestamp, currentUser.Timestamp);
        Assert.Equal(detachedRole.Timestamp, currentRole.Timestamp);
        Assert.NotEqual(oldUser!.Timestamp, currentUser.Timestamp);
        Assert.NotEqual(oldRole!.Timestamp, currentRole.Timestamp);
    }

    [Fact]
    public async Task Store_Relationships_By_Canonical_Name_While_Principal_Ids_Remain_Uids() {
        await using var database = new IdentityDatabase(linq: false);
        var user = new SchemataUser { Name = "canonical-user", UserName = "canonical-user" };
        var role = new SchemataRole { Name = "canonical-role", NormalizedName = "CANONICAL-ROLE", DisplayName = "Canonical role" };
        using (var scope = database.Services.CreateScope()) {
            var users = scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
            var roles = scope.ServiceProvider.GetRequiredService<IRoleStore<SchemataRole>>();
            Assert.True((await users.CreateAsync(user, default)).Succeeded);
            Assert.True((await roles.CreateAsync(role, default)).Succeeded);
            await ((IUserClaimStore<SchemataUser>)users).AddClaimsAsync(user, [new Claim("permission", "read")], default);
            await ((IUserLoginStore<SchemataUser>)users).AddLoginAsync(user, new("provider", "external-key", "Provider"), default);
            await ((IUserAuthenticationTokenStore<SchemataUser>)users).SetTokenAsync(user, "provider", "token", "value", default);
            await ((IUserRoleStore<SchemataUser>)users).AddToRoleAsync(user, role.NormalizedName!, default);
            await ((IRoleClaimStore<SchemataRole>)roles).AddClaimAsync(role, new("permission", "write"), default);
            Assert.Equal(user.Uid.ToString(), await users.GetUserIdAsync(user, default));
            Assert.Equal(role.Uid.ToString(), await roles.GetRoleIdAsync(role, default));
        }
        using (var scope = database.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            Assert.Equal(user.CanonicalName, Assert.Single(await Rows<SchemataUserClaim>(services)).UserId);
            Assert.Equal(user.CanonicalName, Assert.Single(await Rows<SchemataUserLogin>(services)).UserId);
            Assert.Equal(user.CanonicalName, Assert.Single(await Rows<SchemataUserToken>(services)).UserId);
            var link = Assert.Single(await Rows<SchemataUserRole>(services));
            Assert.Equal(user.CanonicalName, link.UserId);
            Assert.Equal(role.CanonicalName, link.RoleId);
            Assert.Equal(role.CanonicalName, Assert.Single(await Rows<SchemataRoleClaim>(services)).RoleId);
            var users = scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
            Assert.Equal(user.Uid, (await ((IUserLoginStore<SchemataUser>)users).FindByLoginAsync("provider", "external-key", default))!.Uid);
            Assert.Equal(user.Uid, Assert.Single(await ((IUserClaimStore<SchemataUser>)users).GetUsersForClaimAsync(new("permission", "read"), default)).Uid);
            Assert.Equal(user.Uid, Assert.Single(await ((IUserRoleStore<SchemataUser>)users).GetUsersInRoleAsync(role.NormalizedName!, default)).Uid);
            Assert.True(await ((IUserRoleStore<SchemataUser>)users).IsInRoleAsync(user, role.NormalizedName!, default));
            Assert.Equal("value", await ((IUserAuthenticationTokenStore<SchemataUser>)users).GetTokenAsync(user, "provider", "token", default));
        }
        using (var scope = database.Services.CreateScope()) {
            Assert.True((await scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>().DeleteAsync(user, default)).Succeeded);
        }
        using (var scope = database.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            Assert.Empty(await Rows<SchemataUserClaim>(services));
            Assert.Empty(await Rows<SchemataUserLogin>(services));
            Assert.Empty(await Rows<SchemataUserToken>(services));
            Assert.Empty(await Rows<SchemataUserRole>(services));
            Assert.Single(await Rows<SchemataRoleClaim>(services));
            Assert.True((await scope.ServiceProvider.GetRequiredService<IRoleStore<SchemataRole>>().DeleteAsync(role, default)).Succeeded);
        }
        using var verify = database.Services.CreateScope();
        Assert.Empty(await Rows<SchemataRoleClaim>(verify.ServiceProvider));
    }
    [Fact]
    public async Task Store_Delete_Cleans_Relationships_Before_Name_Reconstruction() {
        await using var database = new IdentityDatabase(linq: false);
        var user = new SchemataUser { Name = "reuse", UserName = "reuse" };
        using (var scope = database.Services.CreateScope()) {
            var users = scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
            Assert.True((await users.CreateAsync(user, default)).Succeeded);
            await ((IUserLoginStore<SchemataUser>)users).AddLoginAsync(user, new("provider", "old-key", "Provider"), default);
            await ((IUserClaimStore<SchemataUser>)users).AddClaimsAsync(user, [new Claim("permission", "old")], default);
            await ((IUserAuthenticationTokenStore<SchemataUser>)users).SetTokenAsync(user, "provider", "token", "old", default);
            Assert.True((await users.DeleteAsync(user, default)).Succeeded);
        }
        using var fresh = database.Services.CreateScope();
        var store = fresh.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
        var replacement = new SchemataUser { Name = "reuse", UserName = "reuse" };
        Assert.True((await store.CreateAsync(replacement, default)).Succeeded);
        Assert.NotEqual(user.Uid, replacement.Uid);
        Assert.Equal(user.CanonicalName, replacement.CanonicalName);
        Assert.Null(await ((IUserLoginStore<SchemataUser>)store).FindByLoginAsync("provider", "old-key", default));
        Assert.Empty(await ((IUserClaimStore<SchemataUser>)store).GetClaimsAsync(replacement, default));
        Assert.Null(await ((IUserAuthenticationTokenStore<SchemataUser>)store).GetTokenAsync(replacement, "provider", "token", default));
    }

    [Fact]
    public async Task Role_Store_Delete_Cleans_Claims_And_Memberships_Before_Reconstruction() {
        await using var database = new IdentityDatabase(linq: false);
        var role = new SchemataRole { Name = "reused-role", NormalizedName = "REUSED-ROLE", DisplayName = "Reused role" };
        var user = new SchemataUser { Name = "member", UserName = "member" };
        using (var scope = database.Services.CreateScope()) {
            var roles = scope.ServiceProvider.GetRequiredService<IRoleStore<SchemataRole>>();
            var users = scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
            Assert.True((await roles.CreateAsync(role, default)).Succeeded);
            Assert.True((await users.CreateAsync(user, default)).Succeeded);
            await ((IRoleClaimStore<SchemataRole>)roles).AddClaimAsync(role, new("permission", "old"), default);
            await ((IUserRoleStore<SchemataUser>)users).AddToRoleAsync(user, role.NormalizedName!, default);
            Assert.True((await roles.DeleteAsync(role, default)).Succeeded);
        }
        using var fresh = database.Services.CreateScope();
        var store = fresh.ServiceProvider.GetRequiredService<IRoleStore<SchemataRole>>();
        var replacement = new SchemataRole { Name = "reused-role", NormalizedName = "REUSED-ROLE" };
        Assert.True((await store.CreateAsync(replacement, default)).Succeeded);
        Assert.NotEqual(role.Uid, replacement.Uid);
        Assert.Equal(role.CanonicalName, replacement.CanonicalName);
        Assert.Empty(await ((IRoleClaimStore<SchemataRole>)store).GetClaimsAsync(replacement, default));
        Assert.False(await ((IUserRoleStore<SchemataUser>)fresh.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>()).IsInRoleAsync(user, replacement.NormalizedName!, default));
    }

    [Fact]
    public async Task Delete_User_With_A_Stale_Instance_Keeps_User_And_All_Relations() {
        await using var database = new IdentityDatabase(linq: false);
        var user = new SchemataUser { Name = "stale-user", UserName = "stale-user" };
        var role = new SchemataRole { Name = "stale-role", NormalizedName = "STALE-ROLE" };
        using (var scope = database.Services.CreateScope()) {
            var users = scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
            var roles = scope.ServiceProvider.GetRequiredService<IRoleStore<SchemataRole>>();
            Assert.True((await users.CreateAsync(user, default)).Succeeded);
            Assert.True((await roles.CreateAsync(role, default)).Succeeded);
            await ((IUserClaimStore<SchemataUser>)users).AddClaimsAsync(user, [new Claim("permission", "read")], default);
            await ((IUserRoleStore<SchemataUser>)users).AddToRoleAsync(user, role.NormalizedName!, default);
        }
        // A concurrent writer bumps the concurrency stamp, leaving the loaded instance stale.
        using (var scope = database.Services.CreateScope()) {
            var users = scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
            var current = await users.FindByIdAsync(user.Uid.ToString(), default);
            current!.DisplayName = "touched";
            Assert.True((await users.UpdateAsync(current, default)).Succeeded);
        }
        IdentityResult result;
        using (var scope = database.Services.CreateScope()) {
            result = await scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>().DeleteAsync(user, default);
        }
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure));
        using var verify = database.Services.CreateScope();
        var services = verify.ServiceProvider;
        Assert.Single(await Rows<SchemataUser>(services, query => query.Where(u => u.CanonicalName == user.CanonicalName)));
        Assert.Single(await Rows<SchemataUserClaim>(services, query => query.Where(uc => uc.UserId == user.CanonicalName)));
        Assert.Single(await Rows<SchemataUserRole>(services, query => query.Where(ur => ur.UserId == user.CanonicalName)));
    }

    [Fact]
    public async Task Delete_Role_With_A_Stale_Instance_Keeps_Role_Links_And_Claims() {
        await using var database = new IdentityDatabase(linq: false);
        var role = new SchemataRole { Name = "stale-role", NormalizedName = "STALE-ROLE" };
        var user = new SchemataUser { Name = "stale-member", UserName = "stale-member" };
        using (var scope = database.Services.CreateScope()) {
            var roles = scope.ServiceProvider.GetRequiredService<IRoleStore<SchemataRole>>();
            var users = scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
            Assert.True((await roles.CreateAsync(role, default)).Succeeded);
            Assert.True((await users.CreateAsync(user, default)).Succeeded);
            await ((IRoleClaimStore<SchemataRole>)roles).AddClaimAsync(role, new("permission", "read"), default);
            await ((IUserRoleStore<SchemataUser>)users).AddToRoleAsync(user, role.NormalizedName!, default);
        }
        using (var scope = database.Services.CreateScope()) {
            var roles = scope.ServiceProvider.GetRequiredService<IRoleStore<SchemataRole>>();
            var current = await roles.FindByIdAsync(role.Uid.ToString(), default);
            current!.DisplayName = "touched";
            Assert.True((await roles.UpdateAsync(current, default)).Succeeded);
        }
        IdentityResult result;
        using (var scope = database.Services.CreateScope()) {
            result = await scope.ServiceProvider.GetRequiredService<IRoleStore<SchemataRole>>().DeleteAsync(role, default);
        }
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, error => error.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure));
        using var verify = database.Services.CreateScope();
        var services = verify.ServiceProvider;
        Assert.Single(await Rows<SchemataRole>(services, query => query.Where(r => r.CanonicalName == role.CanonicalName)));
        Assert.Single(await Rows<SchemataRoleClaim>(services, query => query.Where(rc => rc.RoleId == role.CanonicalName)));
        Assert.Single(await Rows<SchemataUserRole>(services, query => query.Where(ur => ur.RoleId == role.CanonicalName)));
    }

    private static ValueTask<List<TEntity>> Rows<TEntity>(IServiceProvider services,
        Func<IQueryable<TEntity>, IQueryable<TEntity>>? shape = null) where TEntity : class =>
        services.GetRequiredService<IRepository<TEntity>>().ListAsync(shape).ToListAsync();
}
