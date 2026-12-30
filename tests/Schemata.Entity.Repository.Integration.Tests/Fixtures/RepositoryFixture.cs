using System;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Entity.Repository.Advisors;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Flow.Skeleton.Entities;
using Xunit;

namespace Schemata.Entity.Repository.Integration.Tests.Fixtures;

public sealed class RepositoryFixture : IAsyncLifetime
{
    private SqliteConnection? _connection;
    private ServiceProvider?   _root;

    public async Task InitializeAsync() {
        _connection = new("Data Source=:memory:");
        await _connection.OpenAsync();

        var services = new ServiceCollection();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataProcess>, ResourceNameAdvisor<SchemataProcess>>());

        services.AddDbContextFactory<TestDbContext>(opts => opts.UseSqlite(_connection)
                                                       .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());

        services.AddRepository<SchemataProcess, EfCoreRepository<TestDbContext, SchemataProcess>>();

        _root = services.BuildServiceProvider();

        await using var scope = _root.CreateAsyncScope();
        var       db    = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() {
        if (_root is not null) {
            await _root.DisposeAsync();
        }

        if (_connection is not null) {
            await _connection.DisposeAsync();
        }
    }

    public (IRepository<TEntity> Repository, IServiceScope Scope) CreateScope<TEntity>()
        where TEntity : class {
        var scope      = _root!.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<TEntity>>();
        return (repository, scope);
    }
}