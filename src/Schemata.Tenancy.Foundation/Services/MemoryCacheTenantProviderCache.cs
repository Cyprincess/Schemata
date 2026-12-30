using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Tenancy.Skeleton;

namespace Schemata.Tenancy.Foundation.Services;

/// <summary>
///     LRU <see cref="ITenantProviderCache" /> with capacity-bound eviction and sliding expiration.
///     Disposal of retired providers is deferred until every outstanding lease has been released so
///     active tenant scopes keep their provider.
/// </summary>
public sealed class MemoryCacheTenantProviderCache : ITenantProviderCache, IDisposable, IAsyncDisposable
{
    private readonly int                                       _capacity;
    private readonly AsyncLocal<ImmutableStack<Pending>?>      _constructing = new();
    private readonly object                                    _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _index;
    private readonly LinkedList<Entry>                         _order = [];
    private readonly Dictionary<string, Pending>               _pending = [];
    private readonly HashSet<Entry>                            _cleanup = [];
    private readonly TimeProvider                              _time;
    private readonly TimeSpan                                  _ttl;
    private readonly TimeSpan                                  _sweepInterval;
    private          DateTime                                  _lastSweep;
    private          bool                                      _disposed;

    /// <summary>
    ///     Initializes a new instance with capacity and sliding expiration sourced from <see cref="SchemataTenancyOptions" />.
    /// </summary>
    /// <param name="options">Tenancy options supplying capacity and sliding expiration.</param>
    /// <param name="time">Clock used for sliding-expiration eviction; defaults to the system clock.</param>
    public MemoryCacheTenantProviderCache(IOptions<SchemataTenancyOptions> options, TimeProvider? time = null) {
        _ttl           = options.Value.ProviderSlidingExpiration;
        _capacity      = options.Value.ProviderMaxCapacity;
        _index         = new(_capacity);
        _time          = time ?? TimeProvider.System;
        _sweepInterval = ComputeSweepInterval(_ttl);
        _lastSweep     = _time.GetUtcNow().UtcDateTime;
    }

    #region IDisposable Members

    public void Dispose() {
        var orphaned = RetireAll();
        DisposeProviders(orphaned);
    }

    public async ValueTask DisposeAsync() {
        var orphaned = RetireAll();
        List<Exception>? failures = null;
        foreach (var entry in orphaned) {
            try { await DisposeEntryAsync(entry); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        ThrowFailures(failures);
    }

    #endregion

    #region ITenantProviderCache Members

    public ValueTask<ITenantProviderLease> LeaseVersionAsync(
        string                 id,
        Guid                   version,
        Func<IServiceProvider> create,
        CancellationToken      ct = default,
        Func<bool>?            isCurrent = null
    ) {
        return LeaseKeyAsync($"{id.Length}:{id}:{version:N}", create, ct, isCurrent);
    }

    public async ValueTask RemoveAsync(string id) {
        var          prefix  = $"{id.Length}:{id}:";
        List<Entry>? retired = null;
        lock (_gate) {
            if (_disposed) return;
            foreach (var pair in _pending) {
                if (pair.Key.StartsWith(prefix, StringComparison.Ordinal)) {
                    pair.Value.Cancelled = true;
                    _pending.Remove(pair.Key);
                    pair.Value.Complete();
                }
            }
            var node = _order.First;
            while (node is not null) {
                var next = node.Next;
                if (node.Value.Id.StartsWith(prefix, StringComparison.Ordinal)) {
                    _index.Remove(node.Value.Id);
                    _order.Remove(node);
                    node.Value.Retired = true;
                    (retired ??= []).Add(node.Value);
                }
                node = next;
            }
        }

        await DisposeRetiredAsync(retired);
    }

    #endregion

    private async ValueTask<ITenantProviderLease> LeaseKeyAsync(
        string                 id,
        Func<IServiceProvider> create,
        CancellationToken      ct,
        Func<bool>?            isCurrent
    ) {
        while (true) {
            ct.ThrowIfCancellationRequested();

            Entry?                entry   = null;
            Pending?              pending = null;
            List<Entry>?          retired = null;
            var                   build   = false;
            ITenantProviderLease? lease   = null;
            Exception?            failure = null;

            try {
                lock (_gate) {
                    ThrowIfDisposed();
                    if (isCurrent?.Invoke() == false) throw new TenantProviderInvalidatedException();
                    var now = _time.GetUtcNow().UtcDateTime;
                    if (now - _lastSweep >= _sweepInterval) {
                        _lastSweep = now;
                        retired    = EvictExpiredLocked(now);
                    }

                    if (_index.TryGetValue(id, out var hit)) {
                        if (now - hit.Value.LastAccess >= _ttl) {
                            _order.Remove(hit);
                            _index.Remove(hit.Value.Id);
                            hit.Value.Retired = true;
                            (retired ??= []).Add(hit.Value);
                        } else {
                            _order.Remove(hit);
                            hit.Value.LastAccess = now;
                            _order.AddFirst(hit);
                            hit.Value.ActiveLeases++;
                            entry = hit.Value;
                        }
                    }

                    if (entry is null) {
                        if (_pending.TryGetValue(id, out pending)) {
                            // Construction ownership lives on the per-key Pending. The flow-local
                            // chain holds every build this call stack started, so re-entering any
                            // ancestor key is rejected instead of waiting on itself.
                            if (_constructing.Value?.Contains(pending) == true) {
                                throw new InvalidOperationException(
                                    $"Tenant provider construction for '{id}' cannot reenter the same key.");
                            }
                        } else {
                            pending = new();
                            _pending.Add(id, pending);
                            build = true;
                        }
                    }
                }

                if (entry is not null) {
                    lease = new LeaseHandle(this, entry);
                } else if (build && pending is not null) {
                    lease = await BuildLeaseAsync(id, create, pending, isCurrent);
                }
            } catch (Exception error) { failure = error; }

            try { await DisposeRetiredAsync(retired); }
            catch (Exception error) {
                failure = failure is null ? error : new AggregateException(failure, error);
            }

            if (failure is not null) {
                if (lease is not null) {
                    try { await lease.DisposeAsync(); }
                    catch (Exception error) { throw new AggregateException(failure, error); }
                }

                ExceptionDispatchInfo.Capture(failure).Throw();
            }

            if (lease is not null) {
                if (!ct.IsCancellationRequested) return lease;
                await lease.DisposeAsync();
                throw new OperationCanceledException(ct);
            }

            if (pending is not null && !await pending.Completion.Task.WaitAsync(ct)) {
                lock (_gate) {
                    ThrowIfDisposed();
                }

                throw new TenantProviderInvalidatedException();
            }
        }
    }

    private async ValueTask<ITenantProviderLease> BuildLeaseAsync(
        string                 id,
        Func<IServiceProvider> create,
        Pending                pending,
        Func<bool>?            isCurrent
    ) {
        IServiceProvider provider;
        var              chain    = _constructing.Value ?? ImmutableStack<Pending>.Empty;
        var              previous = _constructing.Value;
        _constructing.Value = chain.Push(pending);
        try {
            provider = create();
        } catch {
            CompletePending(id, pending);
            throw;
        } finally {
            _constructing.Value = previous;
        }

        Entry?       entry   = null;
        List<Entry>? evicted = null;
        bool         disposed;
        lock (_gate) {
            disposed = _disposed;
            if (!disposed
                && !pending.Cancelled
                && isCurrent?.Invoke() != false
                && _pending.TryGetValue(id, out var current)
                && ReferenceEquals(current, pending)) {
                while (_index.Count >= _capacity) {
                    if (!TryEvictOldestLocked(out var victim) || victim is null) {
                        break;
                    }

                    (evicted ??= []).Add(victim);
                }

                entry = new(id, provider, _time.GetUtcNow().UtcDateTime) { ActiveLeases = 1 };
                var node = new LinkedListNode<Entry>(entry);
                _order.AddFirst(node);
                _index.Add(id, node);
                _pending.Remove(id);

                // A new committed version retires the superseded providers of the same tenant;
                // outstanding leases on them keep their captured provider until release.
                var tenantPrefix = id[..(id.LastIndexOf(':') + 1)];
                var cursor       = _order.First;
                while (cursor is not null) {
                    var next = cursor.Next;
                    if (cursor.Value.Id != id && cursor.Value.Id.StartsWith(tenantPrefix, StringComparison.Ordinal)) {
                        _index.Remove(cursor.Value.Id);
                        _order.Remove(cursor);
                        cursor.Value.Retired = true;
                        (evicted ??= []).Add(cursor.Value);
                    }

                    cursor = next;
                }

                if (provider is ILeaseAwareServiceProvider composite) {
                    composite.LeaseSource = () => LeaseEntry(entry);
                }
            } else {
                pending.Cancelled = true;
                if (_pending.TryGetValue(id, out var remaining) && ReferenceEquals(remaining, pending)) {
                    _pending.Remove(id);
                }
            }

            pending.Complete();
        }

        try { await DisposeRetiredAsync(evicted); }
        catch (Exception error) {
            if (entry is not null) {
                try { await ReleaseAsync(entry); }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
            }

            throw;
        }

        if (entry is not null) {
            return new LeaseHandle(this, entry);
        }

        await DisposeProviderAsync(provider);
        if (disposed) {
            throw new ObjectDisposedException(nameof(MemoryCacheTenantProviderCache));
        }

        throw new TenantProviderInvalidatedException();
    }

    private void CompletePending(string id, Pending pending) {
        lock (_gate) {
            if (_pending.TryGetValue(id, out var current) && ReferenceEquals(current, pending)) {
                _pending.Remove(id);
            }

            pending.Complete();
        }
    }

    private List<Entry> RetireAll() {
        lock (_gate) {
            if (_disposed) {
                var retry = new List<Entry>();
                foreach (var entry in _cleanup.ToArray()) {
                    if (TryBeginDisposalLocked(entry)) retry.Add(entry);
                }
                return retry;
            }

            _disposed = true;
            var orphaned = new List<Entry>(_order.Count);
            foreach (var entry in _cleanup.ToArray()) {
                if (TryBeginDisposalLocked(entry)) orphaned.Add(entry);
            }
            foreach (var entry in _order) {
                entry.Retired = true;
                if (TryBeginDisposalLocked(entry)) {
                    orphaned.Add(entry);
                }
            }

            foreach (var pending in _pending.Values) {
                pending.Cancelled = true;
                pending.Complete();
            }

            _order.Clear();
            _index.Clear();
            return orphaned;
        }
    }

    private static TimeSpan ComputeSweepInterval(TimeSpan ttl) {
        if (ttl <= TimeSpan.Zero) {
            return TimeSpan.Zero;
        }

        var floor = TimeSpan.FromSeconds(1);
        if (ttl <= floor) {
            return ttl;
        }

        var quarter = TimeSpan.FromTicks(ttl.Ticks / 4);
        return quarter > floor ? quarter : floor;
    }

    private List<Entry>? EvictExpiredLocked(DateTime now) {
        List<Entry>? expired = null;
        var          node    = _order.Last;
        while (node is not null && now - node.Value.LastAccess >= _ttl) {
            var prev = node.Previous;
            _order.Remove(node);
            _index.Remove(node.Value.Id);
            node.Value.Retired = true;
            (expired ??= []).Add(node.Value);
            node = prev;
        }

        return expired;
    }

    private bool TryEvictOldestLocked(out Entry? victim) {
        var node = _order.Last;
        if (node is null) {
            victim = null;
            return false;
        }

        _order.Remove(node);
        _index.Remove(node.Value.Id);
        node.Value.Retired = true;
        victim             = node.Value;
        return true;
    }

    private void Release(Entry entry) {
        bool dispose;
        lock (_gate) {
            entry.ActiveLeases--;
            dispose = TryBeginDisposalLocked(entry);
        }

        if (dispose) {
            DisposeEntry(entry);
        }
    }

    /// <summary>
    ///     Leases an already-committed entry for a nested scope. The lease is bound to the exact
    ///     entry that owns the caller's provider — it is never rebuilt under the same key — so a
    ///     retired entry cannot be rebound as a new version. Returns null once the entry is
    ///     disposing, or retired with no active lease: nothing pins the provider anymore and the
    ///     caller fails naturally against the disposed provider.
    /// </summary>
    private ITenantProviderLease? LeaseEntry(Entry entry) {
        lock (_gate) {
            if (entry.Disposing || (entry.Retired && entry.ActiveLeases == 0)) return null;
            entry.ActiveLeases++;
            return new LeaseHandle(this, entry);
        }
    }

    private async ValueTask ReleaseAsync(Entry entry) {
        bool dispose;
        lock (_gate) {
            entry.ActiveLeases--;
            dispose = TryBeginDisposalLocked(entry);
        }

        if (dispose) {
            await DisposeEntryAsync(entry);
        }
    }

    private async ValueTask DisposeIfZeroAsync(Entry entry) {
        bool dispose;
        lock (_gate) {
            dispose = TryBeginDisposalLocked(entry);
        }

        if (dispose) {
            await DisposeEntryAsync(entry);
        }
    }

    private async ValueTask DisposeRetiredAsync(List<Entry>? entries) {
        if (entries is null) {
            return;
        }

        List<Exception>? failures = null;
        foreach (var entry in entries) {
            try { await DisposeIfZeroAsync(entry); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }

        ThrowFailures(failures);
    }

    private void DisposeProviders(List<Entry>? entries) {
        if (entries is null) {
            return;
        }

        List<Exception>? failures = null;
        foreach (var entry in entries) {
            try { DisposeEntry(entry); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }

        ThrowFailures(failures);
    }

    private void DisposeEntry(Entry entry) {
        lock (_gate) {
            if (entry.Provider is IAsyncDisposable and not IDisposable) {
                entry.Disposing = false;
                _cleanup.Add(entry);
            } else {
                _cleanup.Remove(entry);
            }
        }
        DisposeProviderSynchronously(entry.Provider);
    }

    private async ValueTask DisposeEntryAsync(Entry entry) {
        lock (_gate) _cleanup.Remove(entry);
        await DisposeProviderAsync(entry.Provider);
    }

    /// <summary>
    ///     Synchronous disposal preserves provider exceptions. Providers that expose only
    ///     asynchronous disposal require the caller to use <see cref="DisposeAsync" />.
    /// </summary>
    private static void DisposeProviderSynchronously(IServiceProvider provider) {
        if (provider is IDisposable disposable) {
            disposable.Dispose();
            return;
        }

        if (provider is IAsyncDisposable) {
            throw new InvalidOperationException(
                $"Tenant provider '{provider.GetType()}' supports only asynchronous disposal; call DisposeAsync instead.");
        }
    }

    private static async ValueTask DisposeProviderAsync(IServiceProvider provider) {
        if (provider is IAsyncDisposable asynchronous) {
            await asynchronous.DisposeAsync();
        } else if (provider is IDisposable disposable) {
            disposable.Dispose();
        }
    }

    private static void ThrowFailures(List<Exception>? failures) {
        if (failures is { Count: 1 }) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is { Count: > 1 }) throw new AggregateException(failures);
    }

    private void ThrowIfDisposed() {
        if (_disposed) {
            throw new ObjectDisposedException(nameof(MemoryCacheTenantProviderCache));
        }
    }

    private static bool TryBeginDisposalLocked(Entry entry) {
        if (entry is not { Retired: true, ActiveLeases: 0, Disposing: false }) {
            return false;
        }

        entry.Disposing = true;
        return true;
    }

    #region Nested type: Entry

    private sealed class Entry
    {
        public Entry(string id, IServiceProvider provider, DateTime lastAccess) {
            Id         = id;
            Provider   = provider;
            LastAccess = lastAccess;
        }

        public string           Id           { get; }
        public DateTime         LastAccess   { get; set; }
        public IServiceProvider Provider     { get; }
        public int              ActiveLeases { get; set; }
        public bool             Retired      { get; set; }
        public bool             Disposing    { get; set; }
    }

    #endregion

    #region Nested type: Pending

    private sealed class Pending
    {
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Cancelled { get; set; }

        public void Complete() { Completion.TrySetResult(!Cancelled); }
    }

    #endregion

    #region Nested type: LeaseHandle

    private sealed class LeaseHandle : ITenantProviderLease
    {
        private readonly MemoryCacheTenantProviderCache _cache;
        private readonly Entry                          _entry;
        private          int                            _released;

        public LeaseHandle(MemoryCacheTenantProviderCache cache, Entry entry) {
            _cache = cache;
            _entry = entry;
        }

        #region ITenantProviderLease Members

        public IServiceProvider Provider => _entry.Provider;

        public void Dispose() {
            var previous = Interlocked.CompareExchange(ref _released, 1, 0);
            if (previous == 2) throw new InvalidOperationException("Tenant provider cleanup requires DisposeAsync.");
            if (previous != 0) return;

            try { _cache.Release(_entry); }
            catch {
                if (_entry.Provider is IAsyncDisposable and not IDisposable) Interlocked.Exchange(ref _released, 2);
                throw;
            }
        }

        public ValueTask DisposeAsync() {
            var previous = Interlocked.Exchange(ref _released, 1);
            return previous switch {
                0 => _cache.ReleaseAsync(_entry),
                2 => _cache.DisposeIfZeroAsync(_entry),
                _ => ValueTask.CompletedTask,
            };
        }

        #endregion
    }

    #endregion
}
