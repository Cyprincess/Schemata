using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Primitives;
using Schemata.Caching.Skeleton;

namespace Schemata.Caching.Memory;

/// <summary>Full-contract backend over one owned in-process cache; separate backends do not share state.</summary>
public sealed class MemoryCacheBackend : ICacheBackend, ISynchronousCacheBackend, IDisposable
{
    private const int StripeCount = 64;

    private readonly object[]     _stripes = CreateStripes();
    private readonly MemoryCache  _cache;
    private readonly TimeProvider _time;
    private readonly long?        _sizeLimit;
    private          int          _state;

    /// <summary>
    ///     Initializes a new <see cref="MemoryCacheBackend" /> with an optional clock and size limit.
    /// </summary>
    public MemoryCacheBackend(TimeProvider? time = null, long? sizeLimit = null) {
        _time      = time ?? TimeProvider.System;
        _sizeLimit = sizeLimit;
        var options = new MemoryCacheOptions { Clock = new Clock(_time) };
        if (sizeLimit is not null) {
            options.SizeLimit = sizeLimit;
        }

        _cache = new(options);
    }

    public byte[]? Get(string key) {
        Enter();
        try {
            return _cache.Get<Entry>(key) is { Bytes: { } bytes } entry && entry.Window?.TryTouch() != false
                ? CloneBytes(bytes)
                : null;
        } finally {
            Exit();
        }
    }

    public Task<byte[]?> GetAsync(string key, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Get(key));
    }

    public void Set(string key, byte[] value, CacheEntryOptions options) {
        ArgumentNullException.ThrowIfNull(value);
        Enter();
        try {
            lock (Stripe(key)) {
                options.Validate();
                var now = _time.GetUtcNow();
                var absolute = options.GetAbsoluteExpiration(now);
                if (absolute <= now) {
                    _cache.Remove(key);
                    return;
                }

                _ = TryStore(key, CloneBytes(value), null, absolute, options.SlidingExpiration);
            }
        } finally {
            Exit();
        }
    }

    public Task SetAsync(string key, byte[] value, CacheEntryOptions options, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        Set(key, value, options);
        return Task.CompletedTask;
    }

    public Task<bool> TryAddAsync(string key, byte[] value, CacheEntryOptions options, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(value);
        Enter();
        try {
            lock (Stripe(key)) {
                options.Validate();
                if (_cache.TryGetValue(key, out _)
                 || (_sizeLimit is { } limit && ComputeSize(value, null) > limit)) {
                    return Task.FromResult(false);
                }

                var now = _time.GetUtcNow();
                var absolute = options.GetAbsoluteExpiration(now);
                if (absolute <= now) return Task.FromResult(false);

                return Task.FromResult(TryStore(key, CloneBytes(value), null, absolute, options.SlidingExpiration));
            }
        } finally {
            Exit();
        }
    }

    public Task<bool> TryReplaceAsync(string key, byte[] expected, byte[] replacement, CacheEntryOptions options, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(replacement);
        Enter();
        try {
            lock (Stripe(key)) {
                options.Validate();
                if (_cache.Get<Entry>(key) is not { Bytes: { } bytes } previous
                 || !bytes.AsSpan().SequenceEqual(expected)
                 || (_sizeLimit is { } limit && ComputeSize(replacement, null) > limit)) {
                    return Task.FromResult(false);
                }

                var now = _time.GetUtcNow();
                var absolute = options.GetAbsoluteExpiration(now);
                if (absolute <= now) return Task.FromResult(false);

                if (TryStore(key, CloneBytes(replacement), null, absolute, options.SlidingExpiration)) {
                    return Task.FromResult(true);
                }

                if (!_cache.TryGetValue(key, out _)
                 && (previous.AbsoluteExpiration is null || previous.AbsoluteExpiration > _time.GetUtcNow())
                 && previous.Window?.HasChanged != true) {
                    var restoreOptions = new MemoryCacheEntryOptions {
                        AbsoluteExpiration = previous.AbsoluteExpiration,
                        Size               = _sizeLimit is not null ? ComputeSize(bytes, null) : null,
                    };
                    StoreEntry(key, previous, restoreOptions);
                }

                return Task.FromResult(false);
            }
        } finally {
            Exit();
        }
    }

    public Task<bool> TryRemoveAsync(string key, byte[] expected, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        Enter();
        try {
            lock (Stripe(key)) {
                if (_cache.Get<Entry>(key)?.Bytes is not { } bytes || !bytes.AsSpan().SequenceEqual(expected)) return Task.FromResult(false);
                _cache.Remove(key);
                return Task.FromResult(true);
            }
        } finally {
            Exit();
        }
    }

    public void Remove(string key) {
        Enter();
        try {
            lock (Stripe(key)) {
                _cache.Remove(key);
            }
        } finally {
            Exit();
        }
    }

    public Task RemoveAsync(string key, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        Remove(key);
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Touches the existing entry lock-free, extending only its sliding window; the
    ///     absolute deadline is preserved and expired entries are not resurrected.
    /// </summary>
    public void Refresh(string key) {
        Enter();
        try {
            _ = _cache.Get<Entry>(key)?.Window?.TryTouch();
        } finally {
            Exit();
        }
    }

    public Task RefreshAsync(string key, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        Refresh(key);
        return Task.CompletedTask;
    }

    public Task CollectionAddAsync(string key, string member, CacheEntryOptions options, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        Enter();
        try {
            lock (Stripe(key)) {
                options.Validate();
                var now = _time.GetUtcNow();
                var absolute = options.GetAbsoluteExpiration(now);
                if (absolute <= now) return Task.CompletedTask;

                var existing = _cache.Get<Entry>(key)?.Members;
                var members = existing is null
                    ? new HashSet<string>(StringComparer.Ordinal)
                    : _sizeLimit is null ? existing : new HashSet<string>(existing, StringComparer.Ordinal);
                members.Add(member);
                _ = TryStore(key, null, members, absolute, options.SlidingExpiration);
            }
            return Task.CompletedTask;
        } finally {
            Exit();
        }
    }

    public Task<IReadOnlyList<string>?> CollectionMembersAsync(string key, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        Enter();
        try {
            lock (Stripe(key)) {
                return Task.FromResult<IReadOnlyList<string>?>(_cache.Get<Entry>(key)?.Members?.ToArray());
            }
        } finally {
            Exit();
        }
    }

    public Task CollectionRemoveAsync(string key, ICollection<string> members, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        Enter();
        try {
            lock (Stripe(key)) {
                if (_cache.Get<Entry>(key) is { Members: { } set } entry) {
                    if (_sizeLimit is null) {
                        foreach (var member in members) set.Remove(member);
                        if (set.Count == 0) _cache.Remove(key);
                    } else {
                        var updated = new HashSet<string>(set, StringComparer.Ordinal);
                        foreach (var member in members) updated.Remove(member);
                        if (updated.Count == 0) {
                            _cache.Remove(key);
                        } else {
                            SetCollectionEntry(key, updated, entry.AbsoluteExpiration, entry.SlidingExpiration);
                        }
                    }
                }
            }
            return Task.CompletedTask;
        } finally {
            Exit();
        }
    }

    public Task CollectionRemoveAsync(string key, string member, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        Enter();
        try {
            lock (Stripe(key)) {
                if (_cache.Get<Entry>(key) is { Members: { } set } entry) {
                    if (_sizeLimit is null) {
                        set.Remove(member);
                        if (set.Count == 0) _cache.Remove(key);
                    } else {
                        var updated = new HashSet<string>(set, StringComparer.Ordinal);
                        updated.Remove(member);
                        if (updated.Count == 0) {
                            _cache.Remove(key);
                        } else {
                            SetCollectionEntry(key, updated, entry.AbsoluteExpiration, entry.SlidingExpiration);
                        }
                    }
                }
            }
            return Task.CompletedTask;
        } finally {
            Exit();
        }
    }

    public Task CollectionClearAsync(string key, CancellationToken ct = default) => RemoveAsync(key, ct);

    private bool TryStore(
        string           key,
        byte[]?          bytes,
        HashSet<string>? members,
        DateTimeOffset?  absolute,
        TimeSpan?        sliding
    ) {
        var window = bytes is not null && sliding is { } duration ? new SlidingWindow(_time, duration) : null;
        var entry = new Entry(bytes, members, absolute, sliding, window);
        StoreEntry(key, entry, new() {
            AbsoluteExpiration = absolute,
            SlidingExpiration  = sliding,
            Size               = _sizeLimit is not null ? ComputeSize(bytes, members) : null,
        });

        return _cache.TryGetValue(key, out Entry? stored) && ReferenceEquals(stored, entry);
    }

    private void StoreEntry(string key, Entry entry, MemoryCacheEntryOptions options) {
        if (entry.Window is { } window) {
            // The window belongs to the value so reinserting it cannot reset its last access.
            options.SlidingExpiration = null;
            options.ExpirationTokens.Add(window);
        }

        _cache.Set(key, entry, options);
    }

    private void SetCollectionEntry(
        string           key,
        HashSet<string>  members,
        DateTimeOffset?  absolute,
        TimeSpan?        sliding
    ) {
        var entryOptions = new MemoryCacheEntryOptions {
            AbsoluteExpiration = absolute,
            SlidingExpiration  = sliding,
        };
        if (_sizeLimit is not null) {
            entryOptions.Size = ComputeSize(null, members);
        }

        _cache.Set(key, new Entry(null, members, absolute, sliding), entryOptions);
    }


    private static byte[] CloneBytes(byte[] bytes) => bytes.Length == 0 ? [] : bytes.ToArray();

    private static long ComputeSize(byte[]? bytes, HashSet<string>? members) {
        if (bytes is not null) {
            return Math.Max(1L, bytes.Length);
        }

        if (members is not null) {
            long total = 0;
            foreach (var member in members) {
                total += Math.Max(1L, member.Length);
            }
            return Math.Max(1L, total);
        }

        return 1L;
    }

    private static object[] CreateStripes() {
        var stripes = new object[StripeCount];
        for (var i = 0; i < stripes.Length; i++) {
            stripes[i] = new();
        }

        return stripes;
    }

    private object Stripe(string key) =>
        _stripes[(uint)StringComparer.Ordinal.GetHashCode(key) & (StripeCount - 1)];

    private void Enter() {
        while (true) {
            var current = Volatile.Read(ref _state);
            if (current < 0) {
                throw new ObjectDisposedException(nameof(MemoryCacheBackend));
            }

            if (Interlocked.CompareExchange(ref _state, current + 1, current) == current) {
                return;
            }
        }
    }

    private void Exit() => Interlocked.Decrement(ref _state);

    public void Dispose() {
        while (true) {
            var current = Volatile.Read(ref _state);
            if (current < 0) {
                return;
            }

            if (Interlocked.CompareExchange(ref _state, current | int.MinValue, current) == current) {
                break;
            }
        }

        var spin = new SpinWait();
        while ((Volatile.Read(ref _state) & int.MaxValue) != 0) {
            spin.SpinOnce();
        }

        _cache.Dispose();
    }

    private sealed record Entry(
        byte[]?          Bytes,
        HashSet<string>? Members,
        DateTimeOffset?  AbsoluteExpiration,
        TimeSpan?        SlidingExpiration,
        SlidingWindow?   Window = null
    );

    private sealed class SlidingWindow(TimeProvider time, TimeSpan duration) : IChangeToken
    {
        private const long Expired = -1;

        private long _lastAccess = time.GetUtcNow().UtcTicks;

        public bool ActiveChangeCallbacks => false;

        public bool HasChanged => !TryAccess(touch: false);

        public IDisposable RegisterChangeCallback(Action<object?> callback, object? state) =>
            CancellationToken.None.Register(callback, state);

        public bool TryTouch() => TryAccess(touch: true);

        private bool TryAccess(bool touch) {
            var now = time.GetUtcNow().UtcTicks;
            while (true) {
                var last = Volatile.Read(ref _lastAccess);
                if (last == Expired) return false;

                var expired = now - last >= duration.Ticks;
                if (!expired && (!touch || now <= last)) return true;

                if (Interlocked.CompareExchange(ref _lastAccess, expired ? Expired : now, last) == last) {
                    return !expired;
                }
            }
        }
    }

    private sealed class Clock(TimeProvider time) : ISystemClock {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }
}
