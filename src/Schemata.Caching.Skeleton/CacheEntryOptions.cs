using System;

namespace Schemata.Caching.Skeleton;

/// <summary>Expiration policy for a cache entry.</summary>
public class CacheEntryOptions
{
    /// <summary>Absolute expiration as a specific point in time.</summary>
    public DateTimeOffset? AbsoluteExpiration { get; set; }

    /// <summary>Positive duration until the entry expires, measured from the write.</summary>
    public TimeSpan? AbsoluteExpirationRelativeToNow { get; set; }

    /// <summary>Positive idle timeout, extended on access up to the absolute deadline.</summary>
    public TimeSpan? SlidingExpiration { get; set; }

    internal void Validate() {
        if (SlidingExpiration is { } sliding) {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sliding, TimeSpan.Zero, nameof(SlidingExpiration));
        }

        if (AbsoluteExpirationRelativeToNow is { } relative) {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(relative, TimeSpan.Zero, nameof(AbsoluteExpirationRelativeToNow));
        }
    }

    internal DateTimeOffset? GetAbsoluteExpiration(DateTimeOffset now) {
        var absolute = AbsoluteExpiration;
        if (AbsoluteExpirationRelativeToNow is not { } relative) return absolute;
        if (absolute is { } deadline && deadline - now <= relative) return deadline;

        return relative >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now.ToUniversalTime() + relative;
    }
}
