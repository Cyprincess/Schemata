namespace Schemata.Push.Skeleton;

/// <summary>Outcome of one <see cref="IPushTransport" /> handling a dispatch.</summary>
public enum TransportStatus
{
    /// <summary>No outcome recorded.</summary>
    Unspecified,

    /// <summary>The transport or upstream provider accepted the message for delivery.</summary>
    Sent,

    /// <summary>The transport does not handle this target and took no action.</summary>
    Skipped,

    /// <summary>The transport attempted delivery and failed.</summary>
    Failed,

    /// <summary>The push service reported the subscription is expired or gone.</summary>
    Expired,
}
