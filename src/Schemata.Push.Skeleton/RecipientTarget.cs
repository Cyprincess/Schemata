using System.Text.Json.Serialization;

namespace Schemata.Push.Skeleton;

/// <summary>Targets a single recipient by canonical name (e.g. <c>users/chino</c>).</summary>
/// <param name="Subject">The recipient canonical name.</param>
/// <param name="Topic">Optional business topic, independent of recipient membership.</param>
public sealed record RecipientTarget(
    string Subject,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Topic = null
) : PushTarget;