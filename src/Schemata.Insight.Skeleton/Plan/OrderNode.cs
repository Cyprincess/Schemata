using System.Collections.Generic;
using Schemata.Expressions.Skeleton;

namespace Schemata.Insight.Skeleton.Plan;

/// <summary>Keys are in priority order and retain their source qualifiers for public field validation.</summary>
public sealed record OrderNode(PlanNode Input, IReadOnlyList<OrderKey> Keys) : PlanNode;