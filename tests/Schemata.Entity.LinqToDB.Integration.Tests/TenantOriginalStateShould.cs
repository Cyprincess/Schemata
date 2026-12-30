using System;
using System.IO;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Xunit;

namespace Schemata.Entity.LinqToDB.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class TenantOriginalStateShould
{
    [Fact]
    public async Task Project_The_Persisted_Original_Not_The_Modified_Value() {
        var path = Path.Combine(Path.GetTempPath(), $"schemata-linq-original-{Guid.NewGuid():N}.db");
        try {
            var mapping = new MappingSchema();
            mapping.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
            var options = new DataOptions().UseSQLite($"Data Source={path};Pooling=False").UseMappingSchema(mapping);
            var services = new ServiceCollection();
            services.AddSingleton<Func<Connection>>(_ => () => new(options));
            services.AddRepository<Row, LinqToDbRepository<Connection, Row>>();
            var tenant = Guid.Parse("00000000-0000-0000-0000-000000000001");
            var row = new Row { Uid = Guid.NewGuid(), TenantUid = tenant };
            using (var database = new Connection(options)) {
                database.CreateTable<Row>();
                database.Insert(row);
            }

            await using var root = services.BuildServiceProvider();
            await using var scope = root.CreateAsyncScope();
            await using var repository = scope.ServiceProvider.GetRequiredService<IRepository<Row>>();
            await using var transaction = repository.Begin();
            var reader = new DefaultOriginalStateReader<Row>();
            var original = await reader.ReadOriginalAsync(repository, row, value => value.TenantUid);
            Assert.True(original.Found);
            Assert.Equal(tenant, original.Value);

            var loaded = Assert.IsType<Row>(await repository.FindAsync([row.Uid]));
            loaded.TenantUid = null;
            original = await reader.ReadOriginalAsync(repository, loaded, value => value.TenantUid);
            Assert.True(original.Found);
            Assert.Equal(tenant, original.Value);
            await transaction.RollbackAsync();
        } finally {
            File.Delete(path);
        }
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("OriginalRows")]
    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    public sealed class Row : IIdentifier
    {
        public Guid Uid { get; set; }
        public Guid? TenantUid { get; set; }
    }

    public sealed class Connection(DataOptions options) : DataConnection(options);
}
