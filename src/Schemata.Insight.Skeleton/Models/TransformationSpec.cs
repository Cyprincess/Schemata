using System.Collections.Generic;

namespace Schemata.Insight.Skeleton.Models;

/// <summary>One transformation in the pipeline; exactly one member is set.</summary>
public sealed class TransformationSpec
{
    public InsightExpression?        Filter  { get; set; }
    /// <summary>The fields to compute; an empty collection has the same meaning as omission.</summary>
    public IList<ComputedFieldSpec>? Compute { get; set; }

    public GroupByTransform?         GroupBy { get; set; }
    public string?                   OrderBy { get; set; }
    public int?                      Skip    { get; set; }
    public int?                      Top     { get; set; }
}