using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

// ReSharper disable once CheckNamespace
namespace System.Linq;

/// <summary>
///     Projection methods for <see cref="IAsyncEnumerable{T}" />.
/// </summary>
public static class AsyncEnumerableExtensions
{
    /// <summary>
    ///     Projects each element of an async sequence using the specified mapping function.
    /// </summary>
    /// <typeparam name="TResult">The projected result type.</typeparam>
    /// <typeparam name="T">The source element type.</typeparam>
    /// <param name="source">The source async enumerable.</param>
    /// <param name="mapper">A mapping function applied to each element.</param>
    /// <param name="ct">A cancellation token.</param>
    /// <returns>An async enumerable of projected elements.</returns>
    public static async IAsyncEnumerable<TResult> Map<TResult, T>(
        this IAsyncEnumerable<T>?                  source,
        Func<T, TResult>                           mapper,
        [EnumeratorCancellation] CancellationToken ct = default
    ) {
        if (source is null) {
            yield break;
        }

        await foreach (var item in source.WithCancellation(ct)) {
            ct.ThrowIfCancellationRequested();
            yield return mapper(item);
        }
    }
}
