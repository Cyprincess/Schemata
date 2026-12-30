using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Exceptions;
using Schemata.Security.Foundation.Internal;
using Xunit;

namespace Schemata.Security.Foundation.Tests;

[Trait("Layer", "Unit")]
public class TransientConflictRetryShould
{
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Honor_Cancellation_Before_And_During_Retry(bool cancelBeforeFirstAttempt) {
        using var cts = new CancellationTokenSource();
        if (cancelBeforeFirstAttempt) cts.Cancel();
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

        Assert.Equal(cancelBeforeFirstAttempt ? 0 : 1, attempts);
    }
}
