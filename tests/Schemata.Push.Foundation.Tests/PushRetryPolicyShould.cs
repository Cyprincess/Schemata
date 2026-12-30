using System;
using Moq;
using Schemata.Push.Skeleton;
using Xunit;

namespace Schemata.Push.Foundation.Tests;

[Trait("Layer", "Unit")]
public sealed class PushRetryPolicyShould
{
    [Theory]
    [InlineData(1, 0, 2)]
    [InlineData(3, 0.5, 12)]
    [InlineData(8, 0.5, 12)]
    public void Compute_Exponential_Backoff_Capped_Before_Applying_Jitter(int attempt, double jitter, int seconds) {
        var now = new DateTimeOffset(2026, 7, 1, 12, 0, 0, TimeSpan.Zero);
        var due = PushRetryPolicy.WaitUntil(now, attempt, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(16), jitter);
        Assert.Equal(now.AddSeconds(seconds), due);
    }

    [Theory]
    [InlineData(1, TransportStatus.Unknown)]
    [InlineData(2, TransportStatus.TransientFailure)]
    public void Stop_On_An_Unknown_Outcome_Or_Exhausted_Attempt_Budget(int attempt, TransportStatus status) {
        var clock = new Mock<TimeProvider>(MockBehavior.Strict);
        var policy = new PushRetryPolicy(new PushBackoff(2, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(16)), clock.Object);
        var delivery = new PushDelivery("deliver-1", "notification-1", new PushEndpoint("partner", "subscriptions/1", Guid.NewGuid()),
            PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "message"u8), null, PushOptions.Default);

        Assert.Null(policy.GetRetry(new PushAttempt(delivery, attempt, DateTimeOffset.UnixEpoch), new TransportResult(status)));
    }
}
