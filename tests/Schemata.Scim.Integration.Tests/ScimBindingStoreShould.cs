using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Scim.Entities;
using Schemata.Scim.Services;
using Xunit;

namespace Schemata.Scim.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ScimBindingStoreShould
{
    [Fact]
    public async Task Binding_Queries_See_Staged_Writes_Only_In_The_Caller_Transaction_And_The_Scope_Can_Recover() {
        using var database = new BindingDatabase();
        await using var services = database.BuildServices();
        await using var scope = services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var store = provider.GetRequiredService<IScimBindingStore>();
        var rolledBackUid = Guid.NewGuid();
        var persistedUid = Guid.NewGuid();
        const string domain = "domain-a";
        const string externalId = "reusable";

        Assert.Null(await store.FindByExternalIdAsync("User", domain, externalId, default));
        await using (var first = provider.GetRequiredService<IRepository<ScimProvisioningBinding>>().Begin()) {
            await store.EnsureAvailableAsync("User", domain, externalId, null, first, default);
            await store.SyncAsync("User", rolledBackUid, domain, externalId, null, first, default);

            var byUid = Assert.IsType<ScimProvisioningBinding>(await store.FindByEntityUidAsync("User", rolledBackUid, domain, first, default));
            Assert.Equal(externalId, byUid.ExternalId);
            Assert.Equal(rolledBackUid, Assert.Single(await store.ListByEntityUidAsync("User", rolledBackUid, first, default)).EntityUid);
            var batch = await store.ListByEntityUidsAsync("User", domain, [rolledBackUid, persistedUid], default, first);
            Assert.Equal(rolledBackUid, Assert.Single(batch).Key);
            var conflict = await Assert.ThrowsAsync<ScimProtocolException>(() =>
                store.EnsureAvailableAsync("User", domain, externalId, persistedUid, first, default));
            Assert.Equal(409, conflict.Status);
            Assert.Equal(ScimConstants.Uniqueness, conflict.ScimType);
            Assert.Null(await store.FindByEntityUidAsync("User", rolledBackUid, domain, default));
            await first.RollbackAsync();
        }

        Assert.Null(await store.FindByEntityUidAsync("User", rolledBackUid, domain, default));
        await using (var second = provider.GetRequiredService<IRepository<ScimProvisioningBinding>>().Begin()) {
            await store.EnsureAvailableAsync("User", domain, externalId, null, second, default);
            await store.SyncAsync("User", persistedUid, domain, externalId, null, second, default);
            await store.SyncAsync("Group", persistedUid, domain, null, null, second, default);
            await second.CommitAsync();
        }

        var persisted = Assert.IsType<ScimProvisioningBinding>(await store.FindByExternalIdAsync("User", domain, externalId, default));
        Assert.Equal(persistedUid, persisted.EntityUid);
        Assert.Null(await store.FindByEntityUidAsync("User", rolledBackUid, domain, default));
        Assert.Null(await store.FindByEntityUidAsync("Group", persistedUid, "domain-b", default));
        var group = Assert.Single(await store.ListByEntityUidAsync("Group", persistedUid, default));
        Assert.Equal(domain, group.ProvisioningDomain);
        Assert.Null(group.ExternalId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Standalone_Lookups_Keep_Returning_Bindings_With_One_Available_Connection(bool scopedRepository) {
        const string domain = "domain-a";
        const string externalId = "known-user";
        var uid = Guid.NewGuid();
        using var database = new BindingDatabase();
        await using var services = database.BuildServices(scopedRepository, new() {
            ResourceType = "User", ProvisioningDomain = domain, EntityUid = uid, ExternalId = externalId,
        }, limitConnections: true);
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IScimBindingStore>();

        Assert.Equal(uid, (await store.FindByExternalIdAsync("User", domain, externalId, default))?.EntityUid);
        Assert.Equal(externalId, (await store.FindByEntityUidAsync("User", uid, domain, default))?.ExternalId);
        Assert.Equal(domain, Assert.Single(await store.ListByEntityUidAsync("User", uid, default)).ProvisioningDomain);
        Assert.Equal(uid, Assert.Single(await store.ListByDomainAsync("User", domain, default)).Key);
        Assert.Equal(externalId, Assert.Single(await store.ListByEntityUidsAsync("User", domain, [uid], default)).Value.ExternalId);
        Assert.Equal(uid, Assert.Single(await store.ListByEntityUidsAsync("User", [uid], default)).EntityUid);
    }

    [Theory]
    [InlineData("EfCore")]
    [InlineData("DecoratedEfCore")]
    [InlineData("LinqToDb")]
    public async Task Standalone_Lookup_And_List_See_A_Binding_Update_Committed_In_The_Same_Scope(string provider) {
        const string domain = "domain-a";
        var uid = Guid.NewGuid();
        using var database = new BindingDatabase();
        await using var services = provider == "LinqToDb"
            ? database.BuildServices()
            : database.BuildEfCoreServices(decorate: provider == "DecoratedEfCore");
        await using var scope = services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IScimBindingStore>();

        await using (var create = scope.ServiceProvider.GetRequiredService<IRepository<ScimProvisioningBinding>>().Begin()) {
            await store.SyncAsync("User", uid, domain, "before", null, create, default);
            await create.CommitAsync();
        }

        Assert.Equal("before", (await store.FindByEntityUidAsync("User", uid, domain, default))?.ExternalId);
        Assert.Equal("before", Assert.Single(await store.ListByDomainAsync("User", domain, default)).Value.ExternalId);

        await using (var update = scope.ServiceProvider.GetRequiredService<IRepository<ScimProvisioningBinding>>().Begin()) {
            var current = Assert.IsType<ScimProvisioningBinding>(
                await store.FindByEntityUidAsync("User", uid, domain, update, default));
            await store.SyncAsync("User", uid, domain, "after", current, update, default);
            await update.CommitAsync();
        }

        Assert.Equal("after", (await store.FindByEntityUidAsync("User", uid, domain, default))?.ExternalId);
        Assert.Equal("after", Assert.Single(await store.ListByDomainAsync("User", domain, default)).Value.ExternalId);
        Assert.Null(await store.FindByExternalIdAsync("User", domain, "before", default));
        Assert.Equal(uid, (await store.FindByExternalIdAsync("User", domain, "after", default))?.EntityUid);
    }

    private sealed class BindingDatabase : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("schemata-scim-");

        private string ConnectionString => $"Data Source={Path.Combine(_directory.FullName, "bindings.db")};Pooling=False";

        public ServiceProvider BuildEfCoreServices(bool decorate) {
            var services = new ServiceCollection();
            services.AddDbContextFactory<BindingDbContext>(options =>
                options.UseSqlite(ConnectionString).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            if (decorate) {
                services.AddRepository<ScimProvisioningBinding, ForwardingBindingRepository>();
            } else {
                services.AddRepository<ScimProvisioningBinding, EfCoreRepository<BindingDbContext, ScimProvisioningBinding>>();
            }

            services.AddSchemataScim();
            var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            using var scope = provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<BindingDbContext>().Database.EnsureCreated();
            return provider;
        }

        public ServiceProvider BuildServices(
            bool scopedRepository = false, ScimProvisioningBinding? seed = null, bool limitConnections = false
        ) {
            var schema = new MappingSchema();
            schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
            var connectionString = ConnectionString;
            var options = new DataOptions().UseSQLite(connectionString).UseMappingSchema(schema);
            using (var connection = new BindingConnection(options)) {
                connection.CreateTable<ScimProvisioningBinding>();
                if (seed is not null) connection.Insert(seed);
            }

            if (limitConnections) {
                var connections = new List<SqliteConnection>();
                options = options.UseConnectionFactory(_ => {
                    if (connections.Exists(connection => connection.State == ConnectionState.Open)) {
                        throw new InvalidOperationException("The binding database has no spare connection.");
                    }

                    var connection = new SqliteConnection(connectionString);
                    connections.Add(connection);
                    return connection;
                });
            }

            var services = new ServiceCollection();
            services.AddSingleton<Func<BindingConnection>>(() => new BindingConnection(options));
            services.AddRepository<ScimProvisioningBinding, LinqToDbRepository<BindingConnection, ScimProvisioningBinding>>();
            if (scopedRepository) {
                services.Replace(ServiceDescriptor.Scoped<IRepository<ScimProvisioningBinding>,
                    LinqToDbRepository<BindingConnection, ScimProvisioningBinding>>());
            }
            services.AddSchemataScim();
            return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        public void Dispose() => _directory.Delete(recursive: true);
    }

    private sealed class ForwardingBindingRepository(
        IServiceProvider services, IDbContextFactory<BindingDbContext> factory
    ) : IRepository<ScimProvisioningBinding>
    {
        private readonly IRepository<ScimProvisioningBinding> _inner =
            new EfCoreRepository<BindingDbContext, ScimProvisioningBinding>(services, factory);

        public AdviceContext AdviceContext => _inner.AdviceContext;

        public IUnitOfWork Begin(IsolationLevel? isolationLevel = null) => _inner.Begin(isolationLevel);
        public void Join(IUnitOfWork uow) => _inner.Join(uow);
        public Task CommitAsync(CancellationToken ct = default) => _inner.CommitAsync(ct);
        public void Dispose() => _inner.Dispose();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();

        public IAsyncEnumerable<TResult> ListAsync<TResult>(
            Func<IQueryable<ScimProvisioningBinding>, IQueryable<TResult>>? predicate,
            CancellationToken ct = default, QueryOptions options = default
        ) => _inner.ListAsync(predicate, ct, options);

        public ValueTask<ScimProvisioningBinding?> GetAsync(
            ScimProvisioningBinding? entity, CancellationToken ct = default, QueryOptions options = default
        ) => _inner.GetAsync(entity, ct, options);

        public ValueTask<TResult?> GetAsync<TResult>(
            ScimProvisioningBinding? entity, CancellationToken ct = default, QueryOptions options = default
        ) => _inner.GetAsync<TResult>(entity, ct, options);

        public ValueTask<ScimProvisioningBinding?> FindAsync(
            object[] keys, CancellationToken ct = default, QueryOptions options = default
        ) => _inner.FindAsync(keys, ct, options);

        public ValueTask<TResult?> FindAsync<TResult>(
            object[] keys, CancellationToken ct = default, QueryOptions options = default
        ) => _inner.FindAsync<TResult>(keys, ct, options);

        public ValueTask<TResult?> FirstOrDefaultAsync<TResult>(
            Func<IQueryable<ScimProvisioningBinding>, IQueryable<TResult>>? predicate,
            CancellationToken ct = default, QueryOptions options = default
        ) => _inner.FirstOrDefaultAsync(predicate, ct, options);

        public ValueTask<TResult?> SingleOrDefaultAsync<TResult>(
            Func<IQueryable<ScimProvisioningBinding>, IQueryable<TResult>>? predicate,
            CancellationToken ct = default, QueryOptions options = default
        ) => _inner.SingleOrDefaultAsync(predicate, ct, options);

        public ValueTask<bool> AnyAsync<TResult>(
            Func<IQueryable<ScimProvisioningBinding>, IQueryable<TResult>>? predicate,
            CancellationToken ct = default, QueryOptions options = default
        ) => _inner.AnyAsync(predicate, ct, options);

        public ValueTask<int> CountAsync<TResult>(
            Func<IQueryable<ScimProvisioningBinding>, IQueryable<TResult>>? predicate,
            CancellationToken ct = default, QueryOptions options = default
        ) => _inner.CountAsync(predicate, ct, options);

        public ValueTask<long> LongCountAsync<TResult>(
            Func<IQueryable<ScimProvisioningBinding>, IQueryable<TResult>>? predicate,
            CancellationToken ct = default, QueryOptions options = default
        ) => _inner.LongCountAsync(predicate, ct, options);

        public ValueTask<long?> EstimateCountAsync<TResult>(
            Func<IQueryable<ScimProvisioningBinding>, IQueryable<TResult>>? predicate,
            CancellationToken ct = default, QueryOptions options = default
        ) => _inner.EstimateCountAsync(predicate, ct, options);

        public Task<MutationResult> AddAsync(
            ScimProvisioningBinding entity, CancellationToken ct = default, MutationOptions options = default
        ) => _inner.AddAsync(entity, ct, options);

        public Task AddRangeAsync(
            IEnumerable<ScimProvisioningBinding> entities, CancellationToken ct = default, MutationOptions options = default
        ) => _inner.AddRangeAsync(entities, ct, options);

        public Task<MutationResult> UpdateAsync(
            ScimProvisioningBinding entity, CancellationToken ct = default, MutationOptions options = default
        ) => _inner.UpdateAsync(entity, ct, options);

        public Task<MutationResult> RemoveAsync(
            ScimProvisioningBinding entity, CancellationToken ct = default, MutationOptions options = default
        ) => _inner.RemoveAsync(entity, ct, options);

        public Task RemoveRangeAsync(
            IEnumerable<ScimProvisioningBinding> entities, CancellationToken ct = default, MutationOptions options = default
        ) => _inner.RemoveRangeAsync(entities, ct, options);
    }

    private sealed class BindingConnection(DataOptions options) : DataConnection(options);

    private sealed class BindingDbContext(DbContextOptions<BindingDbContext> options) : DbContext(options)
    {
        public DbSet<ScimProvisioningBinding> ProvisioningBindings => Set<ScimProvisioningBinding>();
    }
}
