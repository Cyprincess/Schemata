using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Schemata.Expressions.Skeleton;

/// <summary>
///     Stores parsed expression trees, LINQ expression trees, and compiled delegates for expression languages.
/// </summary>
public static class ExpressionCache
{
    private static readonly LruCache<ExpressionCacheKey, IExpressionTree>  Trees       = new(500);
    private static readonly LruCache<ExpressionCacheKey, LambdaExpression> Expressions = new(500);

    private static readonly LruCache<LambdaExpression, Delegate> Delegates = new(200, LambdaReferenceComparer.Instance);

    /// <summary>
    ///     Gets a parsed expression tree from the cache or creates and stores it.
    /// </summary>
    public static IExpressionTree GetOrAddTree(ExpressionCacheKey key, Func<IExpressionTree> factory) {
        return Trees.GetOrAdd(key, factory);
    }

    /// <summary>
    ///     Gets a LINQ expression tree from the cache or creates and stores it.
    /// </summary>
    public static Expression<Func<TContext, TResult>> GetOrAddExpression<TContext, TResult>(
        ExpressionCacheKey                        key,
        Func<Expression<Func<TContext, TResult>>> factory
    ) {
        return (Expression<Func<TContext, TResult>>)Expressions.GetOrAdd(key, factory);
    }

    /// <summary>
    ///     Gets a compiled delegate for a LINQ expression tree or compiles and stores it.
    /// </summary>
    public static Func<TContext, TResult> GetOrAddDelegate<TContext, TResult>(
        Expression<Func<TContext, TResult>> expression
    ) {
        if (expression is null) {
            throw new ArgumentNullException(nameof(expression));
        }

        return (Func<TContext, TResult>)Delegates.GetOrAdd(expression, expression.Compile);
    }

    #region Nested type: LambdaReferenceComparer

    private sealed class LambdaReferenceComparer : IEqualityComparer<LambdaExpression>
    {
        public static readonly LambdaReferenceComparer Instance = new();

        #region IEqualityComparer<LambdaExpression> Members

        public bool Equals(LambdaExpression? x, LambdaExpression? y) { return ReferenceEquals(x, y); }

        public int GetHashCode(LambdaExpression obj) { return RuntimeHelpers.GetHashCode(obj); }

        #endregion
    }

    #endregion

    #region Nested type: LruCache<TKey, TValue>

    private sealed class LruCache<TKey, TValue>
        where TKey : notnull
        where TValue : class
    {
        private readonly int                                    _capacity;
        private readonly object                                 _evictionGate = new();
        private readonly ConcurrentDictionary<TKey, CacheEntry> _map;
        private          long                                   _tick;
        private          int                                    _count;

        /// <summary>
        ///     Creates a cache with the supplied entry capacity and key comparer.
        /// </summary>
        public LruCache(int capacity, IEqualityComparer<TKey>? comparer = null) {
            if (capacity <= 0) {
                throw new ArgumentOutOfRangeException(nameof(capacity));
            }

            _capacity = capacity;
            _map      = new(comparer ?? EqualityComparer<TKey>.Default);
        }

        /// <summary>
        ///     Gets a cached value or creates and stores one for the key.
        /// </summary>
        public TValue GetOrAdd(TKey key, Func<TValue> factory) {
            if (factory is null) {
                throw new ArgumentNullException(nameof(factory));
            }

            if (_map.TryGetValue(key, out var hit)) {
                hit.Touch(Interlocked.Increment(ref _tick));
                return hit.Value;
            }

            var value = factory();
            var entry = new CacheEntry(value, Interlocked.Increment(ref _tick));
            while (true) {
                if (_map.TryAdd(key, entry)) {
                    if (Interlocked.Increment(ref _count) > _capacity) {
                        EvictIfNeeded();
                    }

                    return value;
                }

                // Lost the race; another thread inserted while we were compiling.
                // Return the winning value so the cache stays single-instance per key.
                if (_map.TryGetValue(key, out var existing)) {
                    existing.Touch(Interlocked.Increment(ref _tick));
                    return existing.Value;
                }
            }
        }

        /// <summary>
        ///     Attempts to get a cached value and updates its access sequence when found.
        /// </summary>
        public bool TryGet(TKey key, [NotNullWhen(true)] out TValue? value) {
            if (_map.TryGetValue(key, out var entry)) {
                entry.Touch(Interlocked.Increment(ref _tick));
                value = entry.Value;
                return true;
            }

            value = default;
            return false;
        }

        private void EvictIfNeeded() {
            lock (_evictionGate) {
                while (Volatile.Read(ref _count) > _capacity) {
                    TKey?       oldestKey   = default;
                    CacheEntry? oldestEntry = null;
                    var         oldestTick  = long.MaxValue;

                    foreach (var pair in _map) {
                        var access = pair.Value.LastAccess;
                        if (oldestEntry is null || access < oldestTick) {
                            oldestTick  = access;
                            oldestKey   = pair.Key;
                            oldestEntry = pair.Value;
                        }
                    }

                    if (oldestEntry is null || oldestKey is null) {
                        break;
                    }

                    if (_map.TryRemove(new KeyValuePair<TKey, CacheEntry>(oldestKey, oldestEntry))) {
                        Interlocked.Decrement(ref _count);
                    }
                }
            }
        }


        #region Nested type: CacheEntry

        private sealed class CacheEntry(TValue value, long tick)
        {
            private long _lastAccess = tick;

            public TValue Value { get; } = value;

            public long LastAccess => Volatile.Read(ref _lastAccess);

            public void Touch(long tick) => Volatile.Write(ref _lastAccess, tick);
        }

        #endregion
    }


    #endregion
}
