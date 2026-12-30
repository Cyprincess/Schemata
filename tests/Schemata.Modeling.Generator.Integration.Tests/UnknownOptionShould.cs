using System.Linq;
using Microsoft.CodeAnalysis;
using Xunit;
using static Schemata.Modeling.Generator.Integration.Tests.ModelingCompilation;

namespace Schemata.Modeling.Generator.Integration.Tests;

public sealed class UnknownOptionShould
{
    [Theory]
    [InlineData("Namespace Consumer\n\nEntity Student {\n  string title [unsupported]\n}", 4)]
    [InlineData("Namespace Consumer\n\nEntity Student {\n  long category_id\n  Index category_id [unsupported]\n}", 5)]
    [InlineData("Namespace Consumer\n\nEntity Student {\n  Object response {\n    title [unsupported]\n  }\n}", 5)]
    public void Report_Unknown_Options_As_Skm002_At_The_File_And_Line_Without_Generator_Exception(string dsl, int line) {
        var (_, result) = Generate(dsl, string.Empty);
        Assert.Null(result.Exception);
        var diagnostic = Assert.Single(result.Diagnostics, candidate => candidate.Id == "SKM002");
        var span = diagnostic.Location.GetLineSpan();
        Assert.Equal("first.skm", span.Path);
        Assert.Equal(line - 1, span.StartLinePosition.Line);
    }

    [Fact]
    public void Report_Syntax_Errors_With_The_Existing_File_Scope_Skm002() {
        var (_, result) = Generate("Entity Book { Use Broken< }", string.Empty);
        Assert.Null(result.Exception);
        var diagnostic = Assert.Single(result.Diagnostics, candidate => candidate.Id == "SKM002");
        Assert.Equal(0, diagnostic.Location.GetLineSpan().StartLinePosition.Line);
    }

    [Fact]
    public void Generate_A_Consumer_Of_Known_Field_And_Trait_Options() {
        var (compilation, result) = Generate("Namespace Consumer Trait Marker { string tag } Entity Student { Use Marker string title [primary key] }", """
            public static class Probe {
                public static string Run() {
                    var student = new Consumer.Student { Tag = "verified", Title = "sample" };
                    Consumer.IMarker marker = student;
                    return $"{marker.Tag}:{student.Title}";
                }
            }
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Equal("verified:sample", Execute(compilation));
    }
}
