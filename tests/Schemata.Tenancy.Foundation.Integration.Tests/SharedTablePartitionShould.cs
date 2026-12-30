using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Xunit;
using PrimaryKey = Schemata.Abstractions.Entities.PrimaryKeyAttribute;

namespace Schemata.Tenancy.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class SharedTablePartitionShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_Business_Key_Is_Partitioned_And_Foreign_Write_Is_Rejected(bool linq) {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-shared-table-{Guid.NewGuid():n}.db");
        var sql = $"Data Source={path};Pooling=False";
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        foreach (var uid in new[] { first, second }) {
            manager.Setup(value => value.FindByTenantId(uid, It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new SchemataTenant { Uid = uid, Timestamp = Guid.NewGuid() });
        }
        var services = new ServiceCollection().AddSingleton(manager.Object);
        var tenancy = new SchemataTenancyBuilder<SchemataTenant>(services);
        try {
            if (linq) {
                var mapping = new MappingSchema();
                mapping.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
                var options = new DataOptions().UseSQLite(sql).UseMappingSchema(mapping);
                services.AddSingleton<Func<Connection>>(_ => () => new(options));
                services.AddRepository<Row, LinqToDbRepository<Connection, Row>>();
                tenancy.UseRepositories(builder => {
                    builder.Services.AddTransient<IRepository<Row>, LinqToDbRepository<Connection, Row>>();
                    builder.Services.AddSingleton<Func<Connection>>(_ => () => new(options));
                });
                await using var database = new Connection(options);
                database.CreateTable<Row>();
            } else {
                services.AddDbContextFactory<Database>(options => options.UseSqlite(sql)
                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
                services.AddRepository<Row, EfCoreRepository<Database, Row>>();
                tenancy.UseRepositories(builder => {
                    builder.Services.AddTransient<IRepository<Row>, EfCoreRepository<Database, Row>>();
                    builder.Services.AddDbContextFactory<Database>(options => options.UseSqlite(sql)
                        .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
                });
                await using var database = new Database(new DbContextOptionsBuilder<Database>().UseSqlite(sql)
                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>().Options);
                await database.Database.EnsureCreatedAsync();
            }

            await using var root = services.BuildServiceProvider();
            var optionsForTenants = root.GetRequiredService<IOptions<SchemataTenancyOptions>>();
            await using var cache = new MemoryCacheTenantProviderCache(optionsForTenants);
            var scopes = new SchemataTenantServiceScopeFactory<SchemataTenant>(root,
                new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, optionsForTenants));
            var rows = new List<(Guid? Tenant, Row Entity)>();
            foreach (var (tenant, value) in new (Guid?, string)[] { (first, "first"), (second, "second"), (null, "host") }) {
                await using var scope = await scopes.CreateAsync(new(tenant));
                var repository = scope.ServiceProvider.GetRequiredService<IRepository<Row>>();
                var row = new Row { BusinessKey = "shared", Value = value };
                Assert.Equal(MutationResult.Applied, await repository.AddAsync(row));
                await repository.CommitAsync();
                rows.Add((tenant, row));
            }

            foreach (var (tenant, expected) in rows) {
                await using var scope = await scopes.CreateAsync(new(tenant));
                var repository = scope.ServiceProvider.GetRequiredService<IRepository<Row>>();
                var row = Assert.Single(await repository.ListAsync(query => query, default, new QueryOptions(IgnoreOwner: true)).ToListAsync());
                Assert.Equal("shared", row.BusinessKey);
                Assert.Equal(expected.Value, row.Value);
                Assert.Equal(expected.Uid, row.Uid);
                Assert.Equal(tenant, row.TenantUid);
            }

            var foreign = rows[0].Entity;
            var stamp = foreign.Timestamp;
            await using (var scope = await scopes.CreateAsync(new(second))) {
                var repository = scope.ServiceProvider.GetRequiredService<IRepository<Row>>();
                Assert.Null(await repository.FindAsync([foreign.Uid], default, new QueryOptions(IgnoreOwner: true)));
                foreign.Value = "tampered";
                await Assert.ThrowsAsync<PermissionDeniedException>(async () => {
                    await repository.UpdateAsync(foreign);
                    await repository.CommitAsync();
                });
            }
            await using var reader = await scopes.CreateAsync(new(first));
            var persisted = Assert.IsType<Row>(await reader.ServiceProvider.GetRequiredService<IRepository<Row>>().FindAsync([foreign.Uid]));
            Assert.Equal(first, persisted.TenantUid);
            Assert.Equal("first", persisted.Value);
            Assert.Equal(stamp, persisted.Timestamp);
        } finally {
            File.Delete(path);
        }
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("PartitionRows")]
    [PrimaryKey(nameof(Uid))]
    public sealed class Row : IIdentifier, ITenant, IConcurrency
    {
        public Guid Uid { get; set; }
        public Guid? TenantUid { get; set; }
        [ConcurrencyCheck]
        public Guid Timestamp { get; set; }
        public string BusinessKey { get; set; } = string.Empty;
        public string Value { get; set; } = string.Empty;
    }

    private sealed class Database(DbContextOptions<Database> options) : DbContext(options)
    {
        public DbSet<Row> Rows => Set<Row>();
    }

    private sealed class Connection(DataOptions options) : DataConnection(options);
}
