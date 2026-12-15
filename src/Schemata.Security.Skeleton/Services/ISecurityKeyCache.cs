using System;
using System.Collections.Generic;
using System.Threading;
using Schemata.Security.Skeleton.Entities;

namespace Schemata.Security.Skeleton.Services;

/// <summary>Caches imported key material. Callers select eligible security rows for each operation.</summary>
public interface ISecurityKeyCache
{
    /// <summary>Acquires a lease on the import identified by the row's current material and version.</summary>
    SecurityKeyLease<T>? Borrow<T>(SchemataSecurity row, Func<T?> import) where T : class, IDisposable;

    /// <summary>Evicts absent versions in the observed key set without interrupting existing leases.</summary>
    void Retain<TSecurity>(string? parent, string usage, IReadOnlyList<TSecurity> eligible) where TSecurity : SchemataSecurity;
}

/// <summary>Keeps shared, read-only key material alive until the consumer releases its lease.</summary>
public sealed class SecurityKeyLease<T>(T material, Action release) : IDisposable where T : class, IDisposable
{
    private Action? _release = release;

    public T Material { get; } = material;

    public void Dispose() { Interlocked.Exchange(ref _release, null)?.Invoke(); }
}
