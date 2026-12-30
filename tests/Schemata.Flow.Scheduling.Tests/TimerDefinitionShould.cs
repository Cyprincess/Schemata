using System;
using Microsoft.Extensions.Time.Testing;
using Schemata.Flow.Scheduling.Runtime;
using Schemata.Flow.Skeleton.Models;
using Schemata.Scheduling.Skeleton;
using Xunit;

namespace Schemata.Flow.Scheduling.Tests;

public class TimerDefinitionShould
{
    [Fact]
    public void DurationTimer_RoundTrips() {
        var timer = new TimerDefinition {
            TimerType = TimerType.Duration, TimeExpression = "PT5M",
        };
        var now  = new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(now);

        var schedule = Assert.IsType<OneTimeSchedule>(TimerDefinitionConverter.ToSchedule(timer, time));

        Assert.Equal(now.UtcDateTime.AddMinutes(5), schedule.RunTime);
    }

    [Fact]
    public void DateTimer_PreservesUtcKind() {
        var timer = new TimerDefinition { TimerType = TimerType.Date, TimeExpression = "2030-06-15T10:30:00Z" };

        var schedule = Assert.IsType<OneTimeSchedule>(TimerDefinitionConverter.ToSchedule(timer));

        Assert.Equal(new DateTime(2030, 6, 15, 10, 30, 0, DateTimeKind.Utc), schedule.RunTime);
        Assert.Equal(DateTimeKind.Utc, schedule.RunTime.Kind);
    }
}
