using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Tenancy.Foundation.Services;

internal sealed class TenantDisposal
{
    private readonly object _gate = new();
    private List<object>? _instances;
    private HashSet<object>? _owned;
    private TaskCompletionSource? _drained;
    private int _activating;
    private int _disposed;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public bool RequiresAsync {
        get {
            lock (_gate) {
                if (_instances is null) return false;
                for (var i = 0; i < _instances.Count; i++) {
                    if (_instances[i] is IAsyncDisposable and not IDisposable) return true;
                }
                return false;
            }
        }
    }

    public void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed, this);

    public T Activate<T>(Func<T> create) {
        lock (_gate) {
            ThrowIfDisposed();
            _activating++;
        }

        try {
            var instance = create();
            lock (_gate) {
                if (instance is { } owned && (owned is IDisposable or IAsyncDisposable)
                 && (_owned ??= new(ReferenceEqualityComparer.Instance)).Add(owned)) {
                    (_instances ??= []).Add(owned);
                }
                ThrowIfDisposed();
                return instance;
            }
        } finally {
            lock (_gate) {
                if (--_activating == 0) _drained?.TrySetResult();
            }
        }
    }

    public bool TryBegin(out Task drained) {
        lock (_gate) {
            if (IsDisposed) {
                drained = Task.CompletedTask;
                return false;
            }

            Volatile.Write(ref _disposed, 1);
            // Activations already in flight still hand ownership to this disposal.
            drained = _activating == 0 ? Task.CompletedTask
                : (_drained = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            return true;
        }
    }

    public List<Exception>? DisposeCaptured() {
        var instances = _instances;
        _instances = null;
        _owned = null;

        List<Exception>? failures = null;
        if (instances is null) return failures;
        for (var i = instances.Count - 1; i >= 0; i--) {
            try {
                if (instances[i] is IDisposable disposable) {
                    disposable.Dispose();
                } else if (instances[i] is IAsyncDisposable) {
                    throw new InvalidOperationException("Tenant scopes require DisposeAsync.");
                }
            } catch (Exception error) {
                (failures ??= []).Add(error);
            }
        }
        return failures;
    }

    public async ValueTask<List<Exception>?> DisposeCapturedAsync(Task drained) {
        await drained;
        var instances = _instances;
        _instances = null;
        _owned = null;

        List<Exception>? failures = null;
        if (instances is null) return failures;
        for (var i = instances.Count - 1; i >= 0; i--) {
            try {
                if (instances[i] is IAsyncDisposable asynchronous) {
                    await asynchronous.DisposeAsync();
                } else if (instances[i] is IDisposable disposable) {
                    disposable.Dispose();
                }
            } catch (Exception error) {
                (failures ??= []).Add(error);
            }
        }
        return failures;
    }

    public static void ThrowFailures(List<Exception>? failures) {
        if (failures is { Count: 1 }) {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        if (failures is { Count: > 1 }) {
            throw new AggregateException(failures);
        }
    }
}
