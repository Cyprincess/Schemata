using System;
using Schemata.Abstractions.Resource;

namespace Schemata.Push.Skeleton;

/// <summary>Versioned binding reference identifying one concrete destination for one provider.</summary>
/// <param name="Provider">The stable provider name owning this endpoint.</param>
/// <param name="Reference">An opaque, non-sensitive endpoint reference (such as a canonical subscription name).</param>
/// <param name="Version">The exact binding version authorized for delivery.</param>
public sealed record PushEndpoint(string Provider, string Reference, Guid Version);

/// <summary>Application-level notification intent submitted through <see cref="IPushService" />.</summary>
/// <param name="Id">Application-supplied single-line notification identifier.</param>
/// <param name="Content">Closed versioned content payload or content reference.</param>
/// <param name="Target">Logical audience or explicit <see cref="FixedTarget" /> endpoint list.</param>
/// <param name="Options">Cross-provider delivery options.</param>
/// <param name="Subject">Optional business resource canonical name carried onto scheduled operation metadata.</param>
/// <param name="Source">Application-supplied event origin.</param>
/// <param name="OccurredAt">When the business event occurred, independent of submission or delivery time.</param>
public sealed record PushNotification(
    string                                       Id,
    PushContent                                  Content,
    PushTarget                                   Target,
    PushOptions                                  Options,
    [property: ResourceReference] string?        Subject = null,
    string?                                      Source = null,
    DateTimeOffset?                              OccurredAt = null
);
