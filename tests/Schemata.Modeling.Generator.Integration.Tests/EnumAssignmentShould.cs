using Xunit;
using static Schemata.Modeling.Generator.Integration.Tests.ModelingCompilation;

namespace Schemata.Modeling.Generator.Integration.Tests;

public sealed class EnumAssignmentShould
{
    [Fact]
    public void Generate_The_Assigned_Constants_For_A_Consumer() {
        var (compilation, result) = Generate("Namespace Test.Output\n\nEnum Status { Draft = 7, Published = 31 }", """
            using Test.Output;

            public static class Probe {
                public static string Run() =>
                    $"{typeof(Test.Output.Status).GetEnumUnderlyingType().FullName}:{(int)Status.Draft}:{(int)Status.Published}";
            }
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Equal("System.Int32:7:31", Execute(compilation));
    }
}
