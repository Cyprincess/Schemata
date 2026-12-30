using System.Collections.Generic;
using Xunit;

namespace Schemata.Expressions.Cel.Integration.Tests;

public sealed class TimestampZoneShould
{
    [Fact]
    public void Timestamp_Selector_Uses_The_Named_Zones_Local_Date() {
        Assert.Equal(14L, Evaluate("timestamp('2009-02-13T23:31:30Z').getDate('Australia/Sydney')"));
    }

    [Fact]
    public void Timestamp_Selector_Returns_A_Cel_Error_For_An_Unknown_Named_Zone() {
        var error = Assert.IsType<CelError>(Evaluate("timestamp('2009-02-13T23:31:30Z').getDate('Mars/Olympus')"));
        Assert.Equal("unknown time zone", error.Message);
    }

    private static object? Evaluate(string source) {
        var compiler = new CelCompiler();
        var tree = compiler.Parse(source);
        return compiler.Compile<Dictionary<string, object?>, object?>(tree).Compile()(new());
    }
}
