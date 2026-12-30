using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Stores;
using Xunit;

using Schemata.Identity.Skeleton.Integration.Tests.Fixtures;

namespace Schemata.Identity.Skeleton.Integration.Tests;

[Trait("Layer", "Integration")]
public class DependentCleanupShould
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Leave_Every_Row_Untouched_When_The_Primary_Removal_Is_Blocked(bool linq, bool role) {
        await using var database = new IdentityDatabase(linq, blockPrimary: true);
        await database.SeedAsync();
        using (var scope = database.Services.CreateScope()) {
            MutationResult result;
            if (role) {
                var roles = scope.ServiceProvider.GetRequiredService<IRepository<SchemataRole>>();
                var entity = await roles.SingleOrDefaultAsync(q => q.Where(r => r.CanonicalName == "roles/owner"));
                Assert.NotNull(entity);
                result = await scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataRole>>().DeleteAsync(entity);
            } else {
                var users = scope.ServiceProvider.GetRequiredService<IRepository<SchemataUser>>();
                var entity = await users.SingleOrDefaultAsync(q => q.Where(u => u.CanonicalName == "users/owner"));
                Assert.NotNull(entity);
                result = await scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataUser>>().DeleteAsync(entity);
            }
            Assert.Equal(MutationResult.NoWrite, result);
        }
        Assert.Equal(new[] { 2, 2, 2, 2, 2, 2, 2 }, await database.CountsAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Remove_The_Dependents_With_An_Applied_Store_Delete(bool linq, bool role) {
        await using var database = new IdentityDatabase(linq);
        await database.SeedAsync();
        using (var scope = database.Services.CreateScope()) {
            if (role) {
                var roles = scope.ServiceProvider.GetRequiredService<IRepository<SchemataRole>>();
                var entity = await roles.SingleOrDefaultAsync(q => q.Where(r => r.CanonicalName == "roles/owner"));
                Assert.NotNull(entity);
                var store = scope.ServiceProvider.GetRequiredService<SchemataRoleStore<SchemataRole, SchemataRoleClaim, SchemataUserRole>>();
                Assert.True((await store.DeleteAsync(entity)).Succeeded);
            } else {
                var users = scope.ServiceProvider.GetRequiredService<IRepository<SchemataUser>>();
                var entity = await users.SingleOrDefaultAsync(q => q.Where(u => u.CanonicalName == "users/owner"));
                Assert.NotNull(entity);
                var store = scope.ServiceProvider.GetRequiredService<SchemataUserStore<SchemataUser, SchemataRole, SchemataUserClaim, SchemataUserRole, SchemataUserLogin, SchemataUserToken, SchemataRoleClaim>>();
                Assert.True((await store.DeleteAsync(entity)).Succeeded);
            }
        }
        int[] expected = role ? [2, 1, 1, 2, 1, 2, 2] : [1, 2, 1, 1, 2, 1, 1];
        Assert.Equal(expected, await database.CountsAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Roll_Back_The_Primary_And_Cleanup_When_A_Dependent_Removal_Is_Blocked(bool linq, bool role) {
        await using var database = new IdentityDatabase(linq, blockClaim: true);
        await database.SeedAsync();
        using (var scope = database.Services.CreateScope()) {
            if (role) {
                var roles = scope.ServiceProvider.GetRequiredService<IRepository<SchemataRole>>();
                var entity = await roles.SingleOrDefaultAsync(q => q.Where(r => r.CanonicalName == "roles/owner"));
                Assert.NotNull(entity);
                var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataRole>>();
                await Assert.ThrowsAsync<FailedPreconditionException>(() => mutation.DeleteAsync(entity));
            } else {
                var users = scope.ServiceProvider.GetRequiredService<IRepository<SchemataUser>>();
                var entity = await users.SingleOrDefaultAsync(q => q.Where(u => u.CanonicalName == "users/owner"));
                Assert.NotNull(entity);
                var mutation = scope.ServiceProvider.GetRequiredService<IResourceMutation<SchemataUser>>();
                await Assert.ThrowsAsync<FailedPreconditionException>(() => mutation.DeleteAsync(entity));
            }
        }
        Assert.Equal(new[] { 2, 2, 2, 2, 2, 2, 2 }, await database.CountsAsync());
    }
}
