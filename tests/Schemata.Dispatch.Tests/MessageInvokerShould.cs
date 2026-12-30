using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Schemata.Dispatch.Tests;

[Trait("Layer", "Unit")]
public class MessageInvokerShould
{
    [Fact]
    public async Task Invoke_Starts_Later_Candidates_After_A_Synchronous_Throw_And_Waits_For_Them() {
        var calls = new List<int>();
        var failure = new InvalidOperationException("first");
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<int, string, CancellationToken, Task> run = (id, _, _) => {
            calls.Add(id);
            return id == 1 ? throw failure : complete.Task;
        };

        var invocation = MessageInvoker.InvokeAsync<string, int>("event", [1, 2], run, default);
        var completedBeforeSecond = invocation.IsCompleted;
        complete.SetResult();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => invocation);

        Assert.Equal([1, 2], calls);
        Assert.False(completedBeforeSecond);
        Assert.Same(failure, error);
    }

    [Fact]
    public async Task Invoke_Aggregates_Synchronous_And_Asynchronous_Failures() {
        var first = new InvalidOperationException("first");
        var second = new ArgumentException("second");
        Func<int, string, CancellationToken, Task> run = (id, _, _) =>
            id == 1 ? throw first : Task.FromException(second);

        var error = await Assert.ThrowsAsync<AggregateException>(() =>
            MessageInvoker.InvokeAsync<string, int>("event", [1, 2], run, default));

        Assert.Collection(error.InnerExceptions,
            item => Assert.Same(first, item),
            item => Assert.Same(second, item));
    }

    [Fact]
    public async Task Invoke_Preserves_Multiple_Failures_From_A_Single_Candidate() {
        var first = new InvalidOperationException("first");
        var second = new ArgumentException("second");
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var invocation = MessageInvoker.InvokeAsync<string, int>("event", [1],
            (_, _, _) => Task.WhenAll(Task.FromException(first), pending.Task), default);
        pending.SetException(second);

        var error = await Assert.ThrowsAsync<AggregateException>(() => invocation);
        Assert.Collection(error.InnerExceptions,
            item => Assert.Same(first, item),
            item => Assert.Same(second, item));
    }

    [Fact]
    public async Task Invoke_Preserves_The_Cancellation_Of_A_Single_Candidate() {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var failure = new OperationCanceledException(source.Token);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            MessageInvoker.InvokeAsync<string, int>("event", [1], (_, _, _) => throw failure, source.Token));

        Assert.Same(failure, error);
        Assert.Equal(source.Token, error.CancellationToken);
    }
}
