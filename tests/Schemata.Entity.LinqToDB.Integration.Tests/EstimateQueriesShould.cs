using System.Linq;
using LinqToDB;
using LinqToDB.Data;
using Schemata.Entity.LinqToDB.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Entity.LinqToDB.Integration.Tests;

[Trait("Layer", "Integration")]
public class EstimateQueriesShould
{

    [Fact]
    public void IsTableRoot_ChangedCardinalityOrProjection_RejectsQuery() {
        using var connection = new DataConnection(new DataOptions().UseSQLite("Data Source=:memory:"));
        var table = connection.GetTable<Student>().TableName("Students");

        Assert.True(EstimateQueries.IsTableRoot<Student>(table.OfType<Student>().Expression, "Students"));
        Assert.False(EstimateQueries.IsTableRoot<Student>(table.Where(item => item.Grade == 2).Expression, "Students"));
        Assert.False(EstimateQueries.IsTableRoot<Student>(table.Take(1).Expression, "Students"));
        Assert.False(EstimateQueries.IsTableRoot<Student>(table.Select(item => item.Grade).Expression, "Students"));
        Assert.False(EstimateQueries.IsTableRoot<Student>(table.Concat(table).Expression, "Students"));
        Assert.False(EstimateQueries.IsTableRoot<Student>(table.TableName("OtherStudents").Expression, "Students"));
    }

}
