using System.Collections.Generic;
using System.Text.Json.Serialization;
using Schemata.Insight.Foundation;
using Schemata.Insight.Foundation.Materialization;
using Schemata.Insight.Foundation.Planning;
using Xunit;

namespace Schemata.Insight.Foundation.Tests;

[Trait("Layer", "Unit")]
public class PublicModelBoundaryShould
{
    [Fact]
    public void CyclicPublicGraph_RejectsWithoutUnboundedRecursion() {
        var node = new Node { Value = "visible" };
        node.Next = node;
        Assert.Throws<InsightValidationException>(() => RowMaterializer.ToRow(node, [], "n"));
    }

    [Fact]
    public void SharedAcyclicPublicGraph_PreservesBothReferencesAndHidesSubtypeMembers() {
        var leaf = new Derived { Value = "visible", Secret = "hidden" };
        var row = RowMaterializer.ToRow(new Pair { Left = leaf, Right = leaf }, [], "p");
        foreach (var key in new[] { "left", "right" }) {
            var value = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(row[key]);
            Assert.Equal("visible", value["value"]);
            Assert.False(value.ContainsKey("secret"));
        }
    }

    [Fact]
    public void PublicModel_Follows_The_JsonIgnore_Condition_Of_Each_Member() {
        var value = new DisclosedModel { Visible = "shown", Hidden = "kept-out", Disclosed = "opted-in", Suppressed = "conditional" };

        var row = RowMaterializer.ToRow(value, [], "d");

        Assert.Equal("shown", row["visible"]);
        Assert.Equal("opted-in", row["disclosed"]);
        Assert.False(row.ContainsKey("hidden"));
        Assert.False(row.ContainsKey("suppressed"));
    }

    public class Node { public string? Value { get; set; } public Node? Next { get; set; } [JsonIgnore] public string? Hidden { get; set; } }
    public sealed class Derived : Node { public string? Secret { get; set; } }
    public sealed class Pair { public Node? Left { get; set; } public Node? Right { get; set; } }

    public sealed class DisclosedModel
    {
        public string? Visible { get; set; }

        [JsonIgnore]
        public string? Hidden { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
        public string? Disclosed { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Suppressed { get; set; }
    }
}
