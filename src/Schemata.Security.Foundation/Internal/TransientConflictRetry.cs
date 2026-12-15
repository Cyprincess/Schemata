using System;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Security.Foundation.Internal;

/// <summary>
///     Executes an asynchronous operation with bounded exponential backoff and jitter for
///     transient concurrency conflicts.
/// </summary>
public static class TransientConflictRetry
{
    public static async Task<T> ExecuteAsync<T>(
        Func<int, Task<T>>    action,
        Func<Exception, bool> isTransient,
        CancellationToken     ct,
        int                   maxAttempts = 5
    ) {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(isTransient);
        if (maxAttempts < 1) {
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        }

        for (var attempt = 1; ; attempt++) {
            ct.ThrowIfCancellationRequested();
            try {
                return await action(attempt);
            } catch (Exception ex) when (attempt < maxAttempts && isTransient(ex)) {
                ct.ThrowIfCancellationRequested();
                var baseMs = Math.Min(10 * (1 << Math.Min(attempt - 1, 5)), 200);
                var jitter = Random.Shared.Next(0, baseMs + 1);
                await Task.Delay(baseMs + jitter, ct);
            }
        }
    }
}
