using System.Text.Json.Serialization;

namespace Schemata.Push.Skeleton;

/// <summary>
///     Addresses a push delivery as either a logical audience expanded on initial execution or an
///     explicit <see cref="FixedTarget" /> list of version-bound endpoints. Polymorphic JSON
///     annotations let targets round-trip across scheduled jobs and remote boundaries.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ChannelTarget), "channel")]
[JsonDerivedType(typeof(RecipientTarget), "recipient")]
[JsonDerivedType(typeof(TopicTarget), "topic")]
[JsonDerivedType(typeof(BroadcastTarget), "broadcast")]
[JsonDerivedType(typeof(CustomTarget), "custom")]
[JsonDerivedType(typeof(FixedTarget), "fixed")]
public abstract record PushTarget;
