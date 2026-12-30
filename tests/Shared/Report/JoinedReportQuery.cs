using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Queries;

namespace Schemata.Report.Testing;

internal static class JoinedReportQuery
{
    internal static QueryInsightRequest Create(bool empty) => new() {
        Sources = [new() { Alias = "l", Name = "source-records" }, new() { Alias = "r", Name = "source-records" }],
        Joins = [new() { Left = "l", Right = "r", Kind = JoinKind.Inner, On = new() { Source = "l.value == r.value", Language = "cel" } }],
        Transformations = [
            new() { Filter = new() { Source = $"l.value == {(empty ? 4 : 1)}", Language = "cel" } },
            new() { Compute = [new() { Alias = "token", Expression = new() { Source = "18446744073709551615u", Language = "cel" } }] },
        ],
    };
}
