using Xunit;

namespace Schemata.Modeling.Generator.Tests;

public sealed class EnumAssignmentShould
{
    [Fact]
    public void Accept_Integer_Literals_Within_Int32_Range() {
        var doc = Parser.Document.Parse("Enum Status { Draft = 0, Max = 2147483647 }");

        Assert.NotNull(doc);
        foreach (var value in doc!.Enumerations[0].Values) {
            Assert.True(DocumentGenerator.IsSupportedEnumAssignment(value.Assignment), value.Name);
        }
    }

    [Fact]
    public void Accept_Negative_Integer_Literals_Within_Int32_Range() {
        var doc = Parser.Document.Parse("Enum Status { Min = -2147483648, Draft = -1 }");

        Assert.NotNull(doc);
        foreach (var value in doc!.Enumerations[0].Values) {
            Assert.True(DocumentGenerator.IsSupportedEnumAssignment(value.Assignment), value.Name);
        }
    }

    [Fact]
    public void Accept_Unassigned_Members_Using_Automatic_Numbering() {
        var doc = Parser.Document.Parse("Enum Status { Draft, Published }");

        Assert.NotNull(doc);
        foreach (var value in doc!.Enumerations[0].Values) {
            Assert.True(DocumentGenerator.IsSupportedEnumAssignment(value.Assignment), value.Name);
        }
    }

    [Fact]
    public void Reject_Nonintegral_Or_Out_Of_Range_Or_NonNumeric_Assignments() {
        var doc = Parser.Document.Parse("Enum Status { Fractional = 1.5, Overflow = 3000000000, Text = 'json', Flag = true, Nothing = null }");

        Assert.NotNull(doc);
        foreach (var value in doc!.Enumerations[0].Values) {
            Assert.False(DocumentGenerator.IsSupportedEnumAssignment(value.Assignment), value.Name);
        }
    }

    [Fact]
    public void Reject_Underflow_Negative_Integer_Literals() {
        var doc = Parser.Document.Parse("Enum Status { Underflow = -2147483649 }");

        Assert.NotNull(doc);
        Assert.False(DocumentGenerator.IsSupportedEnumAssignment(doc!.Enumerations[0].Values[0].Assignment));
    }
}
