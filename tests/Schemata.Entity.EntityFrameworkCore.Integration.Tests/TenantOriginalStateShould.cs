using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Xunit;

namespace Schemata.Entity.EntityFrameworkCore.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class TenantOriginalStateShould
{
    private static readonly Guid TenantA = new("00000000-0000-0000-0000-000000000001");

    [Fact]
    public async Task Project_Persisted_Original_Without_Tracking_Or_Returning_Modified_Values() {
        await using var store = await Store.CreateAsync();
        var row = await store.AddAsync(TenantA, "persisted");
        await using var scope = store.Enter();
        await using var repository = scope.ServiceProvider.GetRequiredService<IRepository<Row>>();
        var originalReader = scope.ServiceProvider.GetRequiredService<IOriginalStateReader<Row>>();
        await using var transaction = repository.Begin();
        var original = await originalReader.ReadOriginalAsync(repository, row, value => value.TenantUid);
        Assert.True(original.Found);
        Assert.Equal(TenantA, original.Value);
        Assert.Empty(((IUnitOfWork<Database>)transaction).Context.ChangeTracker.Entries());
        var loaded = (await repository.GetAsync(row))!;
        loaded.TenantUid = null;
        original = await originalReader.ReadOriginalAsync(repository, loaded, value => value.TenantUid);
        Assert.True(original.Found);
        Assert.Equal(TenantA, original.Value);
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task Reject_Original_Admission_Outside_Owning_Context_Or_With_Changed_Key() {
        await using var store = await Store.CreateAsync();
        await using var scope = store.Enter();
        await using var writer = scope.ServiceProvider.GetRequiredService<IRepository<Row>>();
        var originalReader = scope.ServiceProvider.GetRequiredService<IOriginalStateReader<Row>>();
        await using var transaction = writer.Begin();
        var row = new Row { Uid = Guid.NewGuid(), Name = "private", TenantUid = TenantA };
        await writer.AddAsync(row);
        await using var outsider = scope.ServiceProvider.GetRequiredService<IRepository<Row>>();
        Assert.False((await originalReader.ReadOriginalAsync(outsider, row, value => value.TenantUid)).Found);
        await using var joined = scope.ServiceProvider.GetRequiredService<IRepository<Row>>();
        joined.Join(transaction);
        var impostor = new Row { Uid = Guid.Parse("00000000-0000-0000-0000-000000000099"), TenantUid = TenantA };
        Assert.False((await originalReader.ReadOriginalAsync(joined, impostor, value => value.TenantUid)).Found);
        var originalKey = row.Uid;
        row.Uid = impostor.Uid;
        Assert.False((await originalReader.ReadOriginalAsync(joined, row, value => value.TenantUid)).Found);
        row.Uid = originalKey;
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task Tenancy_Tracking_Ignores_AsNoTracking_Reads_And_Isolates_Reused_DbContext() {
        await using var store = await Store.CreateAsync();
        var row = await store.AddAsync(TenantA, "tracked-isolation");

        await using var scope = store.Enter();
        await using var repo  = scope.ServiceProvider.GetRequiredService<IRepository<Row>>();
        var reader            = scope.ServiceProvider.GetRequiredService<IOriginalStateReader<Row>>();
        await using var uow   = repo.Begin();
        var db                = ((IUnitOfWork<Database>)uow).Context;

        var loaded = Assert.Single(await repo.ListAsync(q => q.AsNoTracking()).ToListAsync());
        Assert.Equal(row.Uid, loaded.Uid);
        Assert.Equal(EntityState.Detached, db.Entry(loaded).State);
        loaded.TenantUid = null;
        var original = await reader.ReadOriginalAsync(repo, loaded, value => value.TenantUid);
        Assert.True(original.Found);
        Assert.Equal(TenantA, original.Value);

        await using var plainRepo = scope.ServiceProvider.GetRequiredService<IRepository<Plain>>();
        plainRepo.Join(uow);
        var plain = new Plain { Uid = Guid.NewGuid(), Name = "untenanted" };
        await plainRepo.AddAsync(plain);
        Assert.False((await new DefaultOriginalStateReader<Plain>().ReadOriginalAsync(plainRepo, plain, value => value.Name)).Found);

        var added = new Row { Uid = Guid.NewGuid(), Name = "new-row", TenantUid = TenantA };
        await repo.AddAsync(added);
        Assert.Equal("new-row", (await reader.ReadOriginalAsync(repo, added, value => value.Name)).Value);
        added.Name = "committed-row";
        await uow.CommitAsync();
        var admissions = Assert.IsAssignableFrom<IOriginalStateSource<Row>>(repo);
        var (handled, _) = await admissions.TryReadOriginalAsync(added, value => value.Name, default, default);
        Assert.False(handled);

        await using var committed = scope.ServiceProvider.GetRequiredService<IRepository<Row>>();
        Assert.Equal("committed-row", (await reader.ReadOriginalAsync(committed, added, value => value.Name)).Value);
    }

    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    public sealed class Row : IIdentifier
    {
        public Guid Uid { get; set; }
        public Guid? TenantUid { get; set; }
        public string? Name { get; set; }
    }

    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    public sealed class Plain : IIdentifier
    {
        public Guid Uid { get; set; }
        public string? Name { get; set; }
    }

    private sealed class Database(DbContextOptions<Database> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder model) {
            model.Entity<Row>();
            model.Entity<Plain>();
        }
    }

    private sealed class Store(ServiceProvider root, string path) : IAsyncDisposable
    {
        public static async Task<Store> CreateAsync() {
            var path = Path.Combine(Path.GetTempPath(), $"schemata-original-state-{Guid.NewGuid():N}.db");
            var services = new ServiceCollection();
            services.AddDbContextFactory<Database>(options => options.UseSqlite($"Data Source={path};Pooling=False")
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<Row, EfCoreRepository<Database, Row>>();
            services.AddRepository<Plain, EfCoreRepository<Database, Plain>>();
            services.AddSingleton(Mock.Of<IOriginalStateCapturePolicy>(policy => policy.ShouldCapture(typeof(Row))));
            services.AddScoped<IOriginalStateReader<Row>, EfCoreOriginalStateReader<Row>>();
            var store = new Store(services.BuildServiceProvider(), path);
            try {
                await using var scope = store.Enter();
                await scope.ServiceProvider.GetRequiredService<Database>().Database.EnsureCreatedAsync();
                return store;
            } catch {
                await store.DisposeAsync();
                throw;
            }
        }

        public AsyncServiceScope Enter() => root.CreateAsyncScope();

        public async Task<Row> AddAsync(Guid tenant, string name) {
            await using var scope = Enter();
            await using var repository = scope.ServiceProvider.GetRequiredService<IRepository<Row>>();
            var row = new Row { Uid = Guid.NewGuid(), Name = name, TenantUid = tenant };
            Assert.Equal(MutationResult.Applied, await repository.AddAsync(row));
            await repository.CommitAsync();
            return row;
        }

        public async ValueTask DisposeAsync() {
            await root.DisposeAsync();
            File.Delete(path);
        }
    }
}
