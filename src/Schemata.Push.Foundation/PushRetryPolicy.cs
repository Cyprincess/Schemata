using System;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Foundation;

/// <summary>Exponential backoff settings for scheduled Push delivery retries.</summary>
/// <param name="MaxAttempts">Total attempt budget, including the initial send.</param>
/// <param name="Initial">Positive initial delay before jitter.</param>
/// <param name="Maximum">Maximum delay before jitter, from <paramref name="Initial" /> through 3,650 days.</param>
public sealed record PushBackoff(int MaxAttempts, TimeSpan Initial, TimeSpan Maximum)
{
    internal void Validate() {
        if (MaxAttempts < 1) throw new ArgumentOutOfRangeException(nameof(MaxAttempts));
        if (Initial <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(Initial));
        if (Maximum < Initial || Maximum > TimeSpan.FromDays(3650)) {
            throw new ArgumentOutOfRangeException(nameof(Maximum));
        }
    }
}

internal sealed class PushRetryPolicy(PushBackoff settings, TimeProvider clock) : IPushRetryPolicy
{
    public PushRetry? GetRetry(PushAttempt attempt, TransportResult result) {
        if (result.Status != TransportStatus.TransientFailure || attempt.Number >= settings.MaxAttempts) {
            return null;
        }

        return new PushRetry(settings.MaxAttempts,
            WaitUntil(clock.GetUtcNow(), attempt.Number, settings.Initial, settings.Maximum, Random.Shared.NextDouble()));
    }

    internal static DateTimeOffset WaitUntil(DateTimeOffset now, int number, TimeSpan initial, TimeSpan maximum, double unitJitter) {
        var scaled = initial.TotalSeconds * Math.Pow(2, number - 1);
        var delay = TimeSpan.FromSeconds(Math.Min(maximum.TotalSeconds, scaled) * (0.5 + 0.5 * unitJitter));
        return delay >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;
    }
}
