using System;
using System.IO;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Schemata.Abstractions.Exceptions;
using Schemata.Actor.Foundation.Integration.Tests.Fixtures;
using Schemata.Actor.Skeleton;
using Schemata.Actor.Skeleton.Entities;
using Schemata.Core;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

public sealed class ActorPersistenceIntegrationShould
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Restore_Accepted_Turns_For_Distinct_Actor_Addresses_After_Respawn() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var services = NewEfHost(connection);
        await EnsureSchemaAsync<TestDbContext>(services);
        var system = services.GetRequiredService<IActorSystem>();
        var first = new ActorId("counter", "integration/child");
        var second = new ActorId("counter/integration", "child");
        var actor = await system.GetAsync(first);

        await actor.TellAsync(services, new Increment());
        Assert.Equal(2, await actor.AskAsync<Increment, int>(services, new(), timeout: Deadline));
        Assert.Equal(1, await (await system.GetAsync(second)).AskAsync<Increment, int>(services, new(), timeout: Deadline));
        await system.StopAsync(first).WaitAsync(Deadline);
        await system.StopAsync(second).WaitAsync(Deadline);

        Assert.Equal(2, await ReadCountAsync(services, first));
        Assert.Equal(1, await ReadCountAsync(services, second));
    }

    [Fact]
    public async Task Host_Stop_Drains_Accepted_Tells_Before_The_Next_Host_Loads_State() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var id = new ActorId("counter", "shutdown");
        using (var host = new HostBuilder().ConfigureServices(services => ConfigureEfHost(services, connection)).Build()) {
            await EnsureSchemaAsync<TestDbContext>(host.Services);
            await host.StartAsync().WaitAsync(Deadline);
            try {
                var actor = await host.Services.GetRequiredService<IActorSystem>().GetAsync(id);
                await actor.TellAsync(host.Services, new Increment());
                await actor.TellAsync(host.Services, new Increment());
            } finally {
                await host.StopAsync().WaitAsync(Deadline);
            }

            await using var next = NewEfHost(connection);
            Assert.Equal(2, await ReadCountAsync(next, id));
        }
    }

    [Fact]
    public async Task Missing_Consumer_Name_Advisor_Faults_The_Turn_Without_Advancing_Recovered_State() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var id = new ActorId("counter", "unnamed");
        await using (var services = NewEfHost(connection, supplyName: false)) {
            await EnsureSchemaAsync<TestDbContext>(services);
            var actor = await services.GetRequiredService<IActorSystem>().GetAsync(id);

            await Assert.ThrowsAsync<ValidationException>(() =>
                actor.AskAsync<Increment, int>(services, new(), timeout: Deadline).AsTask());
        }

        await using var next = NewEfHost(connection);
        Assert.Equal(0, await ReadCountAsync(next, id));
        var recovered = await next.GetRequiredService<IActorSystem>().GetAsync(id);
        Assert.Equal(1, await recovered.AskAsync<Increment, int>(next, new(), timeout: Deadline));
    }

    [Fact]
    public async Task Restore_State_Through_The_Host_Defined_Entity() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<SessionDbContext>(options => options.UseSqlite(connection)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SessionActor, EfCoreRepository<SessionDbContext, SessionActor>>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SessionActor>, SessionActorNameAdvisor>());
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseActor<SessionActor>(actor => {
            actor.Register<CounterPersistentActor>("counter");
            actor.UsePersistence();
        });
        builder.Invoke(services);

        await using var root = services.BuildServiceProvider();
        await EnsureSchemaAsync<SessionDbContext>(root);
        var system = root.GetRequiredService<IActorSystem>();
        var id = new ActorId("counter", "custom");
        var actor = await system.GetAsync(id);
        Assert.Equal(1, await actor.AskAsync<Increment, int>(root, new(), timeout: Deadline));
        await system.StopAsync(id).WaitAsync(Deadline);

        Assert.Equal(1, await ReadCountAsync(root, id));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Concurrent_Activations_Recover_A_State_From_A_Successful_Turn(bool linq, bool existing) {
        var initialCount = existing ? 8 : 0;
        const int leftAmount = 2;
        const int rightAmount = 5;
        var directory = Directory.CreateTempSubdirectory("schemata-actor-race-");
        try {
            var id = new ActorId("counter", "same-key");
            var connectionString = $"Data Source={Path.Combine(directory.FullName, "actors.db")};Pooling=False";
            var schema = new MappingSchema();
            schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
            var options = new DataOptions().UseSQLite(connectionString).UseMappingSchema(schema);
            if (linq) {
                using var db = new RaceConnection(options);
                db.CreateTable<SchemataActor>();
            }

            await using (var initial = NewRaceHost()) {
                if (!linq) await EnsureSchemaAsync<TestDbContext>(initial);
                if (existing) {
                    var actor = await initial.GetRequiredService<IActorSystem>().GetAsync(id);
                    Assert.Equal(initialCount, await actor.AskAsync<CounterPersistentActor.AddCount, int>(initial, new(initialCount), timeout: Deadline));
                }
            }

            int?[] replies;
            await using (var first = NewRaceHost())
            await using (var second = NewRaceHost()) {
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var left = TryIncrementAsync(first, id, leftAmount, gate.Task);
                var right = TryIncrementAsync(second, id, rightAmount, gate.Task);
                gate.SetResult();
                replies = await Task.WhenAll(left, right);
            }

            await using var next = NewRaceHost();
            var recovered = await ReadCountAsync(next, id);
            // Each activation saves an opaque snapshot; independent hosts do not merge concurrent turns.
            var combined = initialCount + leftAmount + rightAmount;
            if (replies[0] is { } leftReply) Assert.Contains(leftReply, new[] { initialCount + leftAmount, combined });
            if (replies[1] is { } rightReply) Assert.Contains(rightReply, new[] { initialCount + rightAmount, combined });
            Assert.Contains(recovered, replies);
            var resumed = await next.GetRequiredService<IActorSystem>().GetAsync(id);
            Assert.Equal(recovered + 1, await resumed.AskAsync<Increment, int>(next, new(), timeout: Deadline));

            ServiceProvider NewRaceHost() {
                var services = new ServiceCollection();
                if (linq) {
                    services.AddSingleton<Func<RaceConnection>>(_ => () => new(options));
                    services.AddRepository<SchemataActor, LinqToDbRepository<RaceConnection, SchemataActor>>();
                } else {
                    services.AddDbContextFactory<TestDbContext>(db => db.UseSqlite(connectionString)
                        .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
                    services.AddRepository<SchemataActor, EfCoreRepository<TestDbContext, SchemataActor>>();
                }
                ConfigureActor(services);
                return services.BuildServiceProvider();
            }
        } finally {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<int?> TryIncrementAsync(IServiceProvider services, ActorId id, int amount, Task gate) {
        var actor = await services.GetRequiredService<IActorSystem>().GetAsync(id);
        await gate;
        try {
            return await actor.AskAsync<CounterPersistentActor.AddCount, int>(services, new(amount), timeout: Deadline);
        } catch (Exception error) when (error is AlreadyExistsException or AbortedException) {
            return null;
        }
    }

    private static async Task<int> ReadCountAsync(IServiceProvider services, ActorId id) {
        var actor = await services.GetRequiredService<IActorSystem>().GetAsync(id);
        return await actor.AskAsync<GetCount, int>(services, new(), timeout: Deadline);
    }

    private static async Task EnsureSchemaAsync<TContext>(IServiceProvider services) where TContext : DbContext {
        await using var context = await services.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContextAsync();
        await context.Database.EnsureCreatedAsync();
    }

    private static ServiceProvider NewEfHost(SqliteConnection connection, bool supplyName = true) {
        var services = new ServiceCollection();
        ConfigureEfHost(services, connection, supplyName);
        return services.BuildServiceProvider();
    }

    private static void ConfigureEfHost(IServiceCollection services, SqliteConnection connection, bool supplyName = true) {
        services.AddDbContextFactory<TestDbContext>(options => options.UseSqlite(connection)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataActor, EfCoreRepository<TestDbContext, SchemataActor>>();
        ConfigureActor(services, supplyName);
    }

    private static void ConfigureActor(IServiceCollection services, bool supplyName = true) {
        if (supplyName) {
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataActor>, ActorNameAdvisor>());
        }
        var builder = new SchemataActorBuilder(new(), services);
        builder.Register<CounterPersistentActor>("counter");
        builder.Register<CounterPersistentActor>("counter/integration");
        builder.UsePersistence();
        services.AddSchemataActor();
    }

    private sealed class RaceConnection(DataOptions options) : DataConnection(options);

    private sealed class SessionDbContext(DbContextOptions<SessionDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) {
            model.Entity<SessionActor>();
            base.OnModelCreating(model);
        }
    }
}
