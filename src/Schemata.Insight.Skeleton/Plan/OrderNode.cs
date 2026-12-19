#nullable enable
using System.Collections.Generic;
using Schemata.Expressions.Skeleton;

namespace Schemata.Insight.Skeleton.Plan;

/// <summary>Keys in priority order. Planning binds source fields to alias-qualified paths for both executors.</summary>
public sealed record OrderNode(PlanNode Input, IReadOnlyList<OrderKey> Keys) : PlanNode;