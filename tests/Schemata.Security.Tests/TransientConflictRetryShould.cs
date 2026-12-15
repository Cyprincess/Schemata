using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Exceptions;
using Schemata.Security.Foundation.Internal;
using Xunit;

namespace Schemata.Security.Tests;

[Trait("Layer", "Unit")]
public class TransientConflictRetryShould
{
    [Fact]
    public async Task Retry_Transient_Failures_Up_To_MaxAttempts_And_Return_Result() {
        var attempts = 0;

        var result = await TransientConflictRetry.ExecuteAsync(
            attempt => {
                attempts = attempt;
                if (attempt < 3) {
                    throw new AbortedException();
                }

                return Task.FromResult("ok");
            },
            ex => ex is AbortedException,
            CancellationToken.None,
            maxAttempts: 5);

        Assert.Equal("ok", result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public async Task Stop_Immediately_On_Non_Transient_Exception() {
        var attempts = 0;

        await Assert.ThrowsAsync<InvalidOperationException>(() => TransientConflictRetry.ExecuteAsync<int>(
            attempt => {
                attempts = attempt;
                throw new InvalidOperationException("fatal");
            },
            ex => ex is AbortedException,
            CancellationToken.None,
            maxAttempts: 5));

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Throw_After_Exhausting_MaxAttempts() {
        var attempts = 0;

        await Assert.ThrowsAsync<AbortedException>(() => TransientConflictRetry.ExecuteAsync<int>(
            attempt => {
                attempts = attempt;
                throw new AbortedException();
            },
            ex => ex is AbortedException,
            CancellationToken.None,
            maxAttempts: 4));

        Assert.Equal(4, attempts);
    }

    [Fact]
    public async Task Honor_Cancellation_Before_And_During_Retry() {
        using var cts = new CancellationTokenSource();
        var attempts = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TransientConflictRetry.ExecuteAsync<int>(
            attempt => {
                attempts = attempt;
                cts.Cancel();
                throw new AbortedException();
            },
            ex => ex is AbortedException,
            cts.Token,
            maxAttempts: 5));

        Assert.Equal(1, attempts);
    }
}
