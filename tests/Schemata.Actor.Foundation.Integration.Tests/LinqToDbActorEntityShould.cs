using System;
using System.IO;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Actor.Foundation.Integration.Tests.Fixtures;
using Schemata.Actor.Skeleton;
using Schemata.Core;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

/// <summary>
///     Persists the host-defined <see cref="SessionActor" /> state row through a real
///     <see cref="LinqToDbRepository{TContext,TEntity}" />, proving the entity closes over the
///     provider's model conventions and not only EF Core.
/// </summary>
[Trait("Category", "Integration")]
public sealed class LinqToDbActorEntityShould : IAsyncLifetime
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("schemata-actor-linq-");

    private ServiceProvider? _root;

    #region IAsyncLifetime Members

    public Task InitializeAsync() {
        var schema = new MappingSchema();
        schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
        var path = Path.Combine(_directory.FullName, "actors.db");
        var options = new DataOptions().UseSQLite($"Data Source={path};Pooling=False").UseMappingSchema(schema);

        var services = new ServiceCollection();
        services.TryAddScoped(_ => new SessionConnection(options));
        services.TryAddSingleton<Func<SessionConnection>>(_ => () => new(options));
        services.AddRepository<SessionActor, LinqToDbRepository<SessionConnection, SessionActor>>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SessionActor>, SessionActorNameAdvisor>());

        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseActor<SessionActor>(actor => {
            actor.Register<CounterPersistentActor>("counter");
            actor.UsePersistence();
        });
        builder.Invoke(services);

        _root = services.BuildServiceProvider();

        using var scope      = _root.CreateScope();
        var       connection = scope.ServiceProvider.GetRequiredService<SessionConnection>();
        connection.CreateTable<SessionActor>(tableOptions: TableOptions.CreateIfNotExists);

        return Task.CompletedTask;
    }

    public async Task DisposeAsync() {
        if (_root is not null) {
            await _root.DisposeAsync();
        }

        _directory.Delete(recursive: true);
    }

    #endregion

    [Fact]
    public async Task Recover_The_Host_Defined_State_Through_A_LinqToDb_Repository() {
        await using var caller = _root!.CreateAsyncScope();
        var services = caller.ServiceProvider;
        var system = services.GetRequiredService<IActorSystem>();
        var id = new ActorId("counter", "linqto-db");
        var otherId = new ActorId("counter", "other");
        var actor = await system.GetAsync(id);
        var other = await system.GetAsync(otherId);
        Assert.Equal(1, await actor.AskAsync<Increment, int>(services, new(), timeout: Deadline));
        Assert.Equal(2, await actor.AskAsync<Increment, int>(services, new(), timeout: Deadline));
        Assert.Equal(1, await other.AskAsync<Increment, int>(services, new(), timeout: Deadline));
        await system.StopAsync(id).WaitAsync(Deadline);
        await system.StopAsync(otherId).WaitAsync(Deadline);

        var respawned = await system.GetAsync(id);
        var otherRespawned = await system.GetAsync(otherId);
        Assert.Equal(2, await respawned.AskAsync<GetCount, int>(services, new(), timeout: Deadline));
        Assert.Equal(1, await otherRespawned.AskAsync<GetCount, int>(services, new(), timeout: Deadline));
        await system.StopAsync(id).WaitAsync(Deadline);
        await system.StopAsync(otherId).WaitAsync(Deadline);
    }

    private sealed class SessionConnection(DataOptions options) : DataConnection(options);
}
