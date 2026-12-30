using System;
using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Schemata.Abstractions.Resource;

namespace Schemata.Push.Skeleton;

/// <summary>Identifies one version of a registered destination without specifying its provider.</summary>
/// <param name="Subscription">Canonical subscription name.</param>
/// <param name="BindingVersion">Exact version returned by subscription enrollment or management.</param>
public sealed record SubscriptionRef([property: ResourceReference] string Subscription, Guid BindingVersion);

/// <summary>Targets an explicit list of exact subscription bindings.</summary>
/// <param name="Endpoints">The non-empty list of bindings authorized at submission.</param>
/// <param name="Topic">Optional business topic, independent of subscription membership.</param>
public sealed record FixedTarget(
    ImmutableArray<SubscriptionRef> Endpoints,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Topic = null
) : PushTarget;
