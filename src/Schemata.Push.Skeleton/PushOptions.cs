using System;

namespace Schemata.Push.Skeleton;

/// <summary>Cross-provider delivery options attached to a <see cref="PushNotification" />.</summary>
public sealed record PushOptions
{
    /// <summary>The shared default options instance.</summary>
    public static readonly PushOptions Default = new();

    /// <summary>Relative delivery priority.</summary>
    public PushPriority Priority { get; init; } = PushPriority.Normal;

    /// <summary>General delivery lifetime from submission time.</summary>
    public TimeSpan? TimeToLive { get; init; }

    /// <summary>Replaces an earlier undelivered message sharing the same key when supported by the provider.</summary>
    public string? CollapseKey { get; init; }

    /// <summary>Provider-level deduplication hint.</summary>
    public string? DedupId { get; init; }
}
