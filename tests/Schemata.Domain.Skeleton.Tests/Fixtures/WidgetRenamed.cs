using Schemata.Event.Skeleton;

namespace Schemata.Domain.Skeleton.Tests.Fixtures;

/// <summary>An event carrying enough state to tell two raises apart.</summary>
public sealed record WidgetRenamed(string Name) : IEvent;