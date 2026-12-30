using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Integration.Tests.Fixtures;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Services;
using Schemata.Identity.Skeleton.Stores;
using Xunit;

namespace Schemata.Identity.Skeleton.Integration.Tests;

public sealed class UserPhoneLifecycleShould
{
    [Fact]
    public async Task Tracked_Phone_Change_Uses_The_Persisted_Value_And_Can_Be_Cleared() {
        await using var database = new IdentityDatabase(linq: false, configure: ConfigurePhone);
        var user = new SchemataUser { Name = "change-phone", UserName = "change-phone", PhoneNumber = "+15550001111" };
        using (var scope = database.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            Assert.True((await manager.CreateAsync(user)).Succeeded);
            Assert.Equal("15550001111", user.PhoneNumber);
        }

        using (var scope = database.Services.CreateScope()) {
            var services = scope.ServiceProvider;
            var manager = services.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var store = Assert.IsAssignableFrom<IUserProvisioningStore<SchemataUser>>(services.GetRequiredService<IUserStore<SchemataUser>>());
            var repository = services.GetRequiredService<IRepository<SchemataUser>>();
            await using var transaction = store.BeginProvisioning();
            repository.Join(transaction);
            var tracked = Assert.IsType<SchemataUser>(await repository.FindAsync([user.Uid]));
            tracked.PhoneNumber = "+15550002222";
            Assert.True((await manager.UpdateAsync(tracked, transaction)).Succeeded);
            await transaction.CommitAsync();
        }

        using (var scope = database.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            Assert.Null(await manager.FindByPhoneAsync("+15550001111"));
            var updated = Assert.IsType<SchemataUser>(await manager.FindByPhoneAsync("+15550002222"));
            Assert.Equal(user.Uid, updated.Uid);
            Assert.Equal("15550002222", updated.PhoneNumber);
            Assert.True((await manager.SetPhoneNumberAsync(updated, null)).Succeeded);
        }

        Assert.Null((await database.ReadAsync<SchemataUser>("users/change-phone")).PhoneNumber);
    }

    [Fact]
    public async Task Phone_Confirmation_Stores_Canonical_Digits_Through_The_Manager() {
        await using var database = new IdentityDatabase(linq: false, configure: services => {
            ConfigurePhone(services);
            services.AddIdentityCore<SchemataUser>()
                .AddTokenProvider<PhoneNumberTokenProvider<SchemataUser>>(TokenOptions.DefaultPhoneProvider);
        });
        using (var scope = database.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var user = new SchemataUser { Name = "phone-confirmation", UserName = "phone-confirmation" };
            Assert.True((await manager.CreateAsync(user)).Succeeded);
        }

        using (var scope = database.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<SchemataUserManager<SchemataUser>>();
            var user = Assert.IsType<SchemataUser>(await manager.FindByNameAsync("phone-confirmation"));
            var token = await manager.GenerateChangePhoneNumberTokenAsync(user, "+15550001111");
            Assert.True((await manager.ChangePhoneNumberAsync(user, "+15550001111", token)).Succeeded);
            Assert.Equal("15550001111", user.PhoneNumber);
            Assert.True(user.PhoneNumberConfirmed);
        }

        var stored = await database.ReadAsync<SchemataUser>("users/phone-confirmation");
        Assert.Equal("15550001111", stored.PhoneNumber);
        Assert.True(stored.PhoneNumberConfirmed);
    }

    private static void ConfigurePhone(IServiceCollection services) {
        var normalizer = new Mock<IPhoneNumberNormalizer>(MockBehavior.Strict);
        normalizer.Setup(value => value.NormalizePhoneNumber("+15550001111")).Returns("15550001111");
        normalizer.Setup(value => value.NormalizePhoneNumber("+15550002222")).Returns("15550002222");
        services.AddSingleton(normalizer.Object);
    }
}
