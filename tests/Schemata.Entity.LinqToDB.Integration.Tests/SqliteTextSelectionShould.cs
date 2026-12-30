using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Entity.Repository;
using Xunit;
using TableAttribute = System.ComponentModel.DataAnnotations.Schema.TableAttribute;

namespace Schemata.Entity.LinqToDB.Integration.Tests;

[Trait("Layer", "Integration")]
public class SqliteTextSelectionShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Text_Selection_Accounts_For_Schema_Read_Conversion(bool converted) {
        var mapping = new MappingSchema();
        if (converted) {
            mapping.SetConvertExpression<string, string>(label => label.TrimEnd(), conversionType: ConversionType.FromDatabase);
        }

        await CheckSelectionAsync(mapping, (Row row) => row.Label == "Ada", row => row.Label != "Ada", row => row.Id, converted);
    }

    [Fact]
    public async Task Text_Selection_Rejects_Constructor_Bound_Values() {
        await CheckSelectionAsync(new(), (ConstructorRow row) => row.Label == "Ada", row => row.Label != "Ada", row => row.Id, transformed: true);
    }

    private static async Task CheckSelectionAsync<TEntity>(MappingSchema mapping, Expression<Func<TEntity, bool>> equal,
        Expression<Func<TEntity, bool>> unequal, Func<TEntity, int> id, bool transformed) where TEntity : class {
        var connectionString = $"Data Source=text-selection-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var seed = connection.CreateCommand();
        seed.CommandText = """
            CREATE TABLE TextRows (Id INTEGER PRIMARY KEY, Label TEXT COLLATE NOCASE);
            INSERT INTO TextRows VALUES (1, 'Ada'), (2, 'Ada '), (3, 'ada'), (4, NULL);
            """;
        await seed.ExecuteNonQueryAsync();

        var options = new DataOptions().UseSQLite(connectionString).UseMappingSchema(mapping);
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var repository = new LinqToDbRepository<DataConnection, TEntity>(services, () => new(options));
        var provider = (IExpressionPredicateProvider<TEntity>)repository;
        var rows = await repository.ListAsync<TEntity>(null).ToListAsync();

        await CheckAsync(equal, transformed ? [1, 2] : [1]);
        await CheckAsync(unequal, transformed ? [3, 4] : [2, 3, 4]);

        async Task CheckAsync(Expression<Func<TEntity, bool>> predicate, int[] expected) {
            Assert.Equal(expected, rows.Where(predicate.Compile()).Select(id).Order());
            var prepared = provider.Prepare(predicate);
            if (transformed) {
                Assert.Null(prepared);
            } else {
                Assert.NotNull(prepared);
                var selected = await repository.ListAsync<TEntity>(query => query.Where(prepared)).ToListAsync();
                Assert.Equal(expected, selected.Select(id).Order());
            }
        }
    }

    [Table("TextRows")]
    public sealed class Row
    {
        public int Id { get; set; }
        public string? Label { get; set; }
    }

    [Table("TextRows")]
    public sealed class ConstructorRow(string? label)
    {
        public int Id { get; set; }
        public string? Label { get; set; } = label?.TrimEnd();
    }
}
