using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;

namespace Schemata.Scheduling.Foundation;

internal static class SchedulingRetry
{
    internal const int WriteAttempts = 4;
    internal static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    internal static TimeSpan Delay(TimeSpan interval, double multiplier, double jitter, TimeSpan max) {
        var factor = double.IsNaN(jitter) ? 0 : Math.Clamp(jitter, 0, 1);
        var ticks = interval.Ticks * multiplier * (1 + (factor == 0 ? 0 : (2 * Random.Shared.NextDouble() - 1) * factor));
        if (ticks >= max.Ticks) return max;
        return TimeSpan.FromTicks((long)Math.Max(0, ticks));
    }

    internal static IUnitOfWork BeginWrite<TEntity>(IRepository<TEntity> repository, IsolationLevel? isolation, Action? noWrite)
        where TEntity : class {
        try {
            return repository.Begin(isolation);
        } catch (AbortedException) {
            noWrite?.Invoke();
            throw;
        }
    }

    internal static async Task<T> WriteAsync<T>(Func<Action, Task<T>> write, TimeProvider time, double jitter, CancellationToken ct) {
        for (var attempt = 1; ; attempt++) {
            ct.ThrowIfCancellationRequested();
            var rolledBack = false;
            try {
                return await write(() => rolledBack = true);
            } catch (AbortedException) when (rolledBack && attempt < WriteAttempts && !ct.IsCancellationRequested) {
                await Task.Delay(Delay(TimeSpan.FromMilliseconds(10), 1 << (attempt - 1), jitter,
                                      TimeSpan.FromMilliseconds(250)), time, ct);
            }
        }
    }
}
