using System;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Actor.Foundation.Integration.Tests.Fixtures;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Actor.Skeleton;
using Schemata.Actor.Skeleton.Entities;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

public sealed class ActorRecoveryShould
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    private static readonly ActorId Address = new("counter", "recovery");

    [Fact]
    public async Task Start_With_Empty_State_After_Reactivation_When_Persistence_Is_Not_Enabled() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = NewHost(configure: collection => AddStorage(collection, connection));
        await CreateSchemaAsync(services);
        var system = services.GetRequiredService<IActorSystem>();
        var actor = await system.GetAsync(Address);
        Assert.Equal(1, await actor.AskAsync<Increment, int>(services, new(), timeout: Deadline));
        Assert.Equal(2, await actor.AskAsync<Increment, int>(services, new(), timeout: Deadline));
        await system.StopAsync(Address).WaitAsync(Deadline);

        var revived = await system.GetAsync(Address);
        Assert.Equal(0, await revived.AskAsync<GetCount, int>(services, new(), timeout: Deadline));
        await system.StopAsync(Address).WaitAsync(Deadline);
    }

    [Fact]
    public async Task Fail_The_Persistent_Turn_When_Host_Has_Not_Supplied_A_Repository() {
        await using var services = NewHost(enablePersistence: true);
        var system = services.GetRequiredService<IActorSystem>();
        var actor = await system.GetAsync(Address);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            actor.AskAsync<Increment, int>(services, new(), timeout: Deadline).AsTask());
        Assert.Contains(nameof(IRepository<>), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Recover_An_Accepted_Turn_Through_The_Consumer_Selected_State_Store() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = NewHost(enablePersistence: true, configure: collection => {
            AddStorage(collection, connection);
            collection.AddScoped<EfCoreRepository<TestDbContext, SchemataActor>>();
            collection.AddSingleton(Mock.Of<IRepository<SchemataActor>>(MockBehavior.Strict));
            collection.AddScoped(provider => new ActorStateStore<SchemataActor>(
                provider.GetRequiredService<EfCoreRepository<TestDbContext, SchemataActor>>()));
        });
        await CreateSchemaAsync(services);
        var system = services.GetRequiredService<IActorSystem>();
        var actor = await system.GetAsync(Address);
        Assert.Equal(7, await actor.AskAsync<CounterPersistentActor.AddCount, int>(services, new(7), timeout: Deadline));
        await system.StopAsync(Address).WaitAsync(Deadline);

        var revived = await system.GetAsync(Address);
        Assert.Equal(7, await revived.AskAsync<GetCount, int>(services, new(), timeout: Deadline));
        Assert.Equal(8, await revived.AskAsync<Increment, int>(services, new(), timeout: Deadline));
        await system.StopAsync(Address).WaitAsync(Deadline);
    }

    private static void AddStorage(IServiceCollection services, SqliteConnection connection) {
        services.AddDbContextFactory<TestDbContext>(options => options.UseSqlite(connection)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataActor, EfCoreRepository<TestDbContext, SchemataActor>>();
        services.AddScoped<IRepositoryAddAdvisor<SchemataActor>, ActorNameAdvisor>();
    }

    private static async Task CreateSchemaAsync(IServiceProvider services) {
        await using var db = await services.GetRequiredService<IDbContextFactory<TestDbContext>>().CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
    }

    private static ServiceProvider NewHost(bool enablePersistence = false, Action<IServiceCollection>? configure = null) {
        var services = new ServiceCollection();
        configure?.Invoke(services);
        var builder = new SchemataActorBuilder(new(), services);
        builder.Register<CounterPersistentActor>(Address.Type);
        if (enablePersistence) builder.UsePersistence();
        services.AddSchemataActor();
        return services.BuildServiceProvider();
    }
}
