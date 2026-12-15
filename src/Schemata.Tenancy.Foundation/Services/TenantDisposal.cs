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
    private int _disposed;

    public void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    public object? Capture(object? instance) {
        if (instance is not IDisposable and not IAsyncDisposable) {
            ThrowIfDisposed();
            return instance;
        }

        lock (_gate) {
            var acquired = (_owned ??= new(ReferenceEqualityComparer.Instance)).Add(instance);
            if (_disposed == 0) {
                if (acquired) {
                    (_instances ??= []).Add(instance);
                }
                return instance;
            }

            ObjectDisposedException.ThrowIf(!acquired, this);
        }

        try {
            if (instance is IDisposable disposable) {
                disposable.Dispose();
            } else if (instance is IAsyncDisposable asyncDisposable) {
                var pending = asyncDisposable.DisposeAsync();
                if (pending.IsCompletedSuccessfully) {
                    pending.GetAwaiter().GetResult();
                } else {
                    pending.AsTask().GetAwaiter().GetResult();
                }
            }
        } catch (Exception cleanup) {
            throw new AggregateException(new ObjectDisposedException(nameof(TenantDisposal)), cleanup);
        }

        throw new ObjectDisposedException(nameof(TenantDisposal));
    }

    public bool TryBegin(out List<object>? instances) {
        lock (_gate) {
            if (_disposed != 0) {
                instances = null;
                return false;
            }

            Volatile.Write(ref _disposed, 1);
            instances = _instances;
            _instances = null;
            return true;
        }
    }

    public static List<Exception>? Dispose(List<object>? instances) {
        List<Exception>? failures = null;
        for (var i = (instances?.Count ?? 0) - 1; instances is not null && i >= 0; i--) {
            var instance = instances[i];
            try {
                if (instance is IDisposable disposable) {
                    disposable.Dispose();
                } else {
                    throw new InvalidOperationException(
                        $"'{instance.GetType()}' type only implements IAsyncDisposable. Use DisposeAsync to dispose the container.");
                }
            } catch (Exception error) {
                (failures ??= []).Add(error);
            }
        }
        return failures;
    }

    public static async ValueTask<List<Exception>?> DisposeAsync(List<object>? instances) {
        List<Exception>? failures = null;
        for (var i = (instances?.Count ?? 0) - 1; instances is not null && i >= 0; i--) {
            try {
                if (instances[i] is IAsyncDisposable asyncDisposable) {
                    await asyncDisposable.DisposeAsync();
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
