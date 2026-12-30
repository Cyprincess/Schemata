using System.Linq;
using Xunit;

namespace Schemata.Entity.LinqToDB.Tests;

[Trait("Layer", "Unit")]
public class EstimateQueriesShould
{
    [Theory]
    [InlineData("PostgreSQL.17", "PostgreSql")]
    [InlineData("MySql.8", "MySql")]
    [InlineData("MariaDB.11", "None")]
    [InlineData("SqlServer.2022", "SqlServer")]
    [InlineData("SQLite.MS", "Sqlite")]
    [InlineData("Oracle", "None")]
    public void GetProvider_FamilyName_ReturnsExpectedProvider(string name, string expected) {
        Assert.Equal(expected, EstimateQueries.GetProvider(name).ToString());
    }

    [Fact]
    public void HasMySqlUnsupportedShape_LimitOrGrouping_RejectsQuery() {
        var query = new[] { 1, 2 }.AsQueryable();

        Assert.True(EstimateQueries.HasMySqlUnsupportedShape(query.Take(1).Expression));
        Assert.True(EstimateQueries.HasMySqlUnsupportedShape(query.Skip(1).Expression));
        Assert.True(EstimateQueries.HasMySqlUnsupportedShape(query.GroupBy(value => value).Expression));
        Assert.False(EstimateQueries.HasMySqlUnsupportedShape(query.Where(value => value > 1).Expression));
    }
}
