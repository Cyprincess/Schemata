using System.IO;
using Schemata.Tools;
using Xunit;

namespace Schemata.Common.Tests;

[Trait("Layer", "Unit")]
public sealed class PrecisDataShould
{
    [Fact]
    public void Read_Admitted_Records_As_Unicode_Codepoint_Ranges() {
        var ranges = PrecisData.ParseProperties("""
            <registry xmlns="http://www.iana.org/assignments">
              <record><property>DISALLOWED</property></record>
              <record><codepoint>0041-005A</codepoint><property>PVALID</property></record>
              <record><codepoint>00B7</codepoint><property>CONTEXTO</property></record>
            </registry>
            """);

        Assert.Collection(ranges,
            range => Assert.Equal((0x41, 0x5A, PrecisProperty.Valid), (range.Start, range.End, range.Value)),
            range => Assert.Equal((0xB7, 0xB7, PrecisProperty.ContextO), (range.Start, range.End, range.Value)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<codepoint> </codepoint>")]
    [InlineData("<codepoint><part>0041</part></codepoint>")]
    [InlineData("<codepoint>0041-NOTHEX</codepoint>")]
    [InlineData("<codepoint>005A-0041</codepoint>")]
    public void Reject_An_Admitted_Record_With_No_Valid_Codepoint(string codepoint) {
        var error = Assert.Throws<InvalidDataException>(() => PrecisData.ParseProperties($"""
            <registry xmlns="http://www.iana.org/assignments">
              <record><codepoint>0041</codepoint><property>PVALID</property></record>
              <record>{codepoint}<property>CONTEXTJ</property></record>
            </registry>
            """));

        Assert.Contains("codepoint", error.Message);
        Assert.Contains("line 3", error.Message);
    }
}
