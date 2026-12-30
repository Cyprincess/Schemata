using System;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Scheduling.Skeleton;
using Xunit;

namespace Schemata.Scheduling.Foundation.Tests;

public sealed class WaitOperationHandlerShould
{
    [Theory]
    [InlineData(10, 10)]
    [InlineData(2000, 2000)]
    [InlineData(300000, 30000)]
    [InlineData(null, 30000)]
    public async Task Returns_Current_Snapshot_When_The_Bounded_Deadline_Elapses(int? requestedMs, int expectedMs) {
        const string name = "operations/example";
        using var caller = new CancellationTokenSource();
        var deadline = new TaskCompletionSource<(TimerCallback Signal, object? State, TimeSpan Due)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var time = new Mock<TimeProvider>(MockBehavior.Strict);
        time.Setup(clock => clock.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), Timeout.InfiniteTimeSpan))
            .Returns((TimerCallback signal, object? state, TimeSpan due, TimeSpan _) => {
                deadline.SetResult((signal, state, due));
                return Mock.Of<ITimer>();
            });
        var operations = new Mock<IOperationService>(MockBehavior.Strict);
        operations.Setup(service => service.WaitAsync(name, It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken token) => {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("The wait must finish through cancellation.");
            });
        var snapshot = new Operation { CanonicalName = name, Done = false };
        operations.Setup(service => service.GetAsync(name, caller.Token)).ReturnsAsync(snapshot);
        var handler = new WaitOperationHandler(operations.Object, time.Object);

        var result = handler.HandleAsync(new() {
            CanonicalName = name, Timeout = requestedMs is int ms ? TimeSpan.FromMilliseconds(ms) : null,
        }, EmptyAdvice(), caller.Token);
        try {
            var (signal, state, due) = await deadline.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), due);
            Assert.False(result.IsCompleted);
            signal(state);
            var returned = await result.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(name, returned.CanonicalName);
            Assert.False(returned.Done);
            operations.Verify(service => service.WaitAsync(name, It.IsAny<CancellationToken>()), Times.Once);
            operations.Verify(service => service.GetAsync(name, caller.Token), Times.Once);
        } finally {
            await caller.CancelAsync();
        }
    }

    [Fact]
    public async Task Propagates_Unrelated_Cancellation_Without_Reading_A_Snapshot() {
        const string name = "operations/example";
        var failure = new OperationCanceledException("The selected operation service stopped waiting.");
        var operations = new Mock<IOperationService>(MockBehavior.Strict);
        operations.Setup(service => service.WaitAsync(name, It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        var handler = new WaitOperationHandler(operations.Object);

        Assert.Same(failure, await Assert.ThrowsAsync<OperationCanceledException>(() => handler.HandleAsync(
            new() { CanonicalName = name, Timeout = TimeSpan.FromSeconds(30) }, EmptyAdvice())));
        operations.Verify(service => service.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static AdviceContext EmptyAdvice() => new(Mock.Of<IServiceProvider>());
}
