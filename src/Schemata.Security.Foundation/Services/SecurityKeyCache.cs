using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;

namespace Schemata.Security.Foundation.Services;

/// <summary>Process-local LRU of imported material; security row selection remains authoritative.</summary>
public sealed class SecurityKeyCache : ISecurityKeyCache, IDisposable
{
    private const int Capacity = 128;
    private readonly object _gate = new();
    private readonly LinkedList<Entry> _recent = new();
    private readonly Dictionary<Key, LinkedListNode<Entry>> _entries = new();
    private bool _disposed;

    public SecurityKeyLease<T>? Borrow<T>(SchemataSecurity row, Func<T?> import) where T : class, IDisposable {
        var key = new Key(new(row), typeof(T));
        LinkedListNode<Entry> node;
        Entry? evicted = null;
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(key, out var current)) {
                node = current;
                _recent.Remove(node);
            } else {
                // A custom store may leave either stamp unset or reuse it for different material.
                // The version is an eviction hint; the immutable import inputs determine equality.
                for (var candidate = _recent.Last; candidate is not null; candidate = candidate.Previous) {
                    if (key.Supersedes(candidate.Value.Key)) {
                        evicted = Remove(candidate);
                        break;
                    }
                }
                if (_recent.Count == Capacity && _recent.Last is { } oldest) {
                    evicted = Remove(oldest);
                }
                node = new(new(key, () => import()));
                _entries.Add(key, node);
            }
            _recent.AddFirst(node);
            node.Value.Retain();
        }

        var entry = node.Value;
        try {
            evicted?.Release();
            if (entry.Imported is T material) {
                return new(material, entry.Release);
            }
        } catch {
            ReleaseFailed(node);
            throw;
        }
        ReleaseFailed(node);
        return null;
    }

    public void Retain<TSecurity>(string? parent, string usage, IReadOnlyList<TSecurity> eligible) where TSecurity : SchemataSecurity {
        RowIdentity? only = eligible.Count == 1 ? new(eligible[0]) : null;
        HashSet<RowIdentity>? active = null;
        if (eligible.Count > 1) {
            active = new(eligible.Count);
            foreach (var row in eligible) active.Add(new(row));
        }

        List<Entry>? retired = null;
        lock (_gate) {
            for (var node = _recent.First; node is not null;) {
                var next = node.Next;
                var row = node.Value.Key.Row;
                if (row.Parent == parent && row.Usage == usage && typeof(TSecurity).IsAssignableFrom(row.Entity)
                 && !(active?.Contains(row) ?? row == only)) {
                    (retired ??= []).Add(Remove(node));
                }
                node = next;
            }
        }
        if (retired is not null) {
            foreach (var entry in retired) entry.Release();
        }
    }

    public void Dispose() {
        Entry[] retired;
        lock (_gate) {
            if (_disposed) return;
            _disposed = true;
            retired = new Entry[_recent.Count];
            _recent.CopyTo(retired, 0);
            _recent.Clear();
            _entries.Clear();
        }
        foreach (var entry in retired) entry.Release();
    }

    private void ReleaseFailed(LinkedListNode<Entry> node) {
        Entry? retired;
        lock (_gate) {
            retired = node.List is null ? null : Remove(node);
        }
        retired?.Release();
        node.Value.Release();
    }

    private Entry Remove(LinkedListNode<Entry> node) {
        _recent.Remove(node);
        _entries.Remove(node.Value.Key);
        return node.Value;
    }

    private sealed class Entry(Key key, Func<IDisposable?> import)
    {
        private readonly Lazy<IDisposable?> _material = new(import);
        private int _references = 1;

        public Key Key { get; } = key;
        public IDisposable? Imported => _material.Value;

        public void Retain() { Interlocked.Increment(ref _references); }

        public void Release() {
            if (Interlocked.Decrement(ref _references) == 0 && _material.IsValueCreated) {
                _material.Value?.Dispose();
            }
        }
    }

    private readonly record struct Key(RowIdentity Row, Type Projection)
    {
        public bool Supersedes(Key old) => Row.Uid != Guid.Empty && Row.Timestamp != old.Row.Timestamp
            && Row.Entity == old.Row.Entity && Projection == old.Projection && Row.Uid == old.Row.Uid
            && Row.Parent == old.Row.Parent && Row.Usage == old.Row.Usage;
    }

    private readonly record struct RowIdentity(
        Type Entity, Guid Uid, Guid Timestamp, string? Parent, string? Usage,
        string? Kind, string? Algorithm, string? Kid, Fingerprint? Value
    ) {
        public RowIdentity(SchemataSecurity row) : this(
            row.GetType(), row.Uid, row.Timestamp, row.Parent, row.Usage,
            row.Kind, row.Algorithm, row.Kid, row.Value is { } value ? Fingerprint.Create(value) : null) { }
    }

    private readonly record struct Fingerprint(ulong A, ulong B, ulong C, ulong D)
    {
        public static Fingerprint Create(string value) {
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(MemoryMarshal.AsBytes(value.AsSpan()), digest);
            return new(BinaryPrimitives.ReadUInt64LittleEndian(digest), BinaryPrimitives.ReadUInt64LittleEndian(digest[8..]),
                BinaryPrimitives.ReadUInt64LittleEndian(digest[16..]), BinaryPrimitives.ReadUInt64LittleEndian(digest[24..]));
        }
    }
}
