using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Exceptions;
using Schemata.Security.Foundation.Internal;
using Xunit;

namespace Schemata.Security.Foundation.Integration.Tests;

public sealed class TransientConflictRetryShould
{
    [Fact]
    public async Task Retry_Transient_Failures_And_Return_The_Third_Attempts_Result() {
        var attempts = new List<int>();

        var result = await TransientConflictRetry.ExecuteAsync(
            attempt => {
                attempts.Add(attempt);
                if (attempt < 3) {
                    throw new AbortedException();
                }

                return Task.FromResult("ok");
            },
            ex => ex is AbortedException,
            CancellationToken.None,
            maxAttempts: 5);

        Assert.Equal("ok", result);
        Assert.Equal(new[] { 1, 2, 3 }, attempts);
    }

    [Fact]
    public async Task Throw_After_Exhausting_MaxAttempts() {
        var attempts = new List<int>();

        await Assert.ThrowsAsync<AbortedException>(() => TransientConflictRetry.ExecuteAsync<int>(
            attempt => {
                attempts.Add(attempt);
                throw new AbortedException();
            },
            ex => ex is AbortedException,
            CancellationToken.None,
            maxAttempts: 4));

        Assert.Equal(new[] { 1, 2, 3, 4 }, attempts);
    }
}
