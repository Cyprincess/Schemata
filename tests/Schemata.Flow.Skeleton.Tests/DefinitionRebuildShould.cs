using System;
using System.Linq;
using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Models;
using Xunit;

namespace Schemata.Flow.Skeleton.Tests;

public class DefinitionRebuildShould
{
    [Fact]
    public void Generate_Identical_Element_Names_Across_Definition_Rebuilds() {
        var first  = new ApprovalProcess();
        var second = new ApprovalProcess();

        Assert.Equal(
            first.AllElements.Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal).ToList(),
            second.AllElements.Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal).ToList());

        Assert.Equal(
            first.AllFlows.Select(f => $"{f.Source.Name}->{f.Target.Name}").OrderBy(n => n, StringComparer.Ordinal).ToList(),
            second.AllFlows.Select(f => $"{f.Source.Name}->{f.Target.Name}").OrderBy(n => n, StringComparer.Ordinal).ToList());

        var names = first.AllElements.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("Start", names);
        Assert.Contains("Await_Review", names);
        Assert.Contains("Catch_Await_Review_Approved", names);
        Assert.Contains("Catch_Await_Review_Rejected", names);
        Assert.Contains("End_Ship", names);
        Assert.Contains("End_Refund", names);
    }

}
