using System;
using Xunit;

namespace Schemata.Modeling.Generator.Tests;

public sealed class UnknownOptionShould
{
    [Theory]
    [InlineData("Entity Student {\n  string title [unsupported]\n}", "field", "unsupported")]
    [InlineData("Entity Student {\n  long category_id\n  Index category_id [unsupported]\n}", "pointer", "unsupported")]
    [InlineData("Entity Student {\n  Object response {\n    title [unsupported]\n  }\n}", "view", "unsupported")]
    public void Reject_Unknown_Options_With_The_Source_Offset_At_The_Parser_Boundary(string input, string kind, string name) {
        var exception = Assert.Throws<UnknownOptionException>(() => Parser.Document.Parse(input));
        Assert.Equal(kind, exception.Kind);
        Assert.Equal(name, exception.Name);
        Assert.Equal(input.IndexOf(name, StringComparison.Ordinal), exception.Offset);
    }
}
