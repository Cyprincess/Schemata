using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Identity.Skeleton.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class StoreConcurrencyShould
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Owner_Reports_A_Stale_Write_And_Preserves_The_Winner(bool linq, bool role, bool delete) {
        await using var database = new IdentityDatabase(linq);
        await database.SeedAsync();
        if (role) {
            await CompareAsync<SchemataRole>(database, "roles/owner",
                (services, entity) => services.GetRequiredService<IRoleStore<SchemataRole>>().UpdateAsync(entity, default),
                (services, entity) => services.GetRequiredService<IRoleStore<SchemataRole>>().DeleteAsync(entity, default), delete);
        } else {
            await CompareAsync<SchemataUser>(database, "users/owner",
                (services, entity) => services.GetRequiredService<IUserStore<SchemataUser>>().UpdateAsync(entity, default),
                (services, entity) => services.GetRequiredService<IUserStore<SchemataUser>>().DeleteAsync(entity, default), delete);
        }

        if (delete) {
            Assert.Equal(new[] { 2, 2, 2, 2, 2, 2, 2 }, await database.CountsAsync());
        }
    }

    private static async Task CompareAsync<TEntity>(IdentityDatabase database, string name,
        Func<IServiceProvider, TEntity, Task<IdentityResult>> update,
        Func<IServiceProvider, TEntity, Task<IdentityResult>> delete,
        bool remove) where TEntity : class, ICanonicalName, IDescriptive {
        var stale = await database.ReadAsync<TEntity>(name);
        var winner = await database.ReadAsync<TEntity>(name);
        winner.DisplayName = "Winner";
        await using (var scope = database.Services.CreateAsyncScope()) {
            Assert.True((await update(scope.ServiceProvider, winner)).Succeeded);
        }

        stale.DisplayName = "Stale";
        await using (var scope = database.Services.CreateAsyncScope()) {
            var result = await (remove ? delete : update)(scope.ServiceProvider, stale);
            Assert.False(result.Succeeded);
            Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(result.Errors).Code);
        }

        Assert.Equal("Winner", (await database.ReadAsync<TEntity>(name)).DisplayName);
    }
}
