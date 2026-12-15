using System;
using System.Threading;
using Schemata.Abstractions.Resource;

namespace Schemata.Resource.Skeleton.Advisors;

/// <summary>
///     Tracks the active <see cref="ResourceDispatchExecution" /> stack within the current DI scope
///     bound to each owning dispatch request envelope so nested dispatches cannot read or mutate
///     an unrelated outer execution.
/// </summary>
public sealed class ResourceDispatchExecutionAccessor
{
    private readonly AsyncLocal<Node?> _current = new();

    /// <summary>
    ///     Gets the active execution bound to <paramref name="request" />, or <see langword="null" />
    ///     when the active frame belongs to a different request or carries no execution.
    /// </summary>
    public ResourceDispatchExecution? GetFor(object request) {
        ArgumentNullException.ThrowIfNull(request);
        var node = _current.Value;
        return node is not null && ReferenceEquals(node.Request, request) ? node.Execution : null;
    }

    /// <summary>
    ///     Pushes an execution frame bound to <paramref name="request" /> onto the async-flow stack
    ///     and restores the prior frame on disposal.
    /// </summary>
    public IDisposable Push(object request, ResourceDispatchExecution? execution) {
        ArgumentNullException.ThrowIfNull(request);
        var prior = _current.Value;
        var next  = new Node(request, execution, prior);
        _current.Value = next;
        return new Scope(this, next);
    }

    private sealed class Node(object request, ResourceDispatchExecution? execution, Node? previous)
    {
        public object Request { get; } = request;
        public ResourceDispatchExecution? Execution { get; } = execution;
        public Node? Previous { get; } = previous;
    }

    private sealed class Scope(ResourceDispatchExecutionAccessor owner, Node node) : IDisposable
    {
        private bool _disposed;

        public void Dispose() {
            if (_disposed) {
                return;
            }

            _disposed = true;
            owner._current.Value = node.Previous;
        }
    }
}

