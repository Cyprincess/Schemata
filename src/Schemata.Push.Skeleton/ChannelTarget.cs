using System.Text.Json.Serialization;

namespace Schemata.Push.Skeleton;

/// <summary>Targets subscriptions explicitly joined to a named channel.</summary>
/// <param name="Channel">The channel identifier.</param>
/// <param name="Topic">Optional business topic, independent of channel membership.</param>
public sealed record ChannelTarget(
    string Channel,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Topic = null
) : PushTarget;