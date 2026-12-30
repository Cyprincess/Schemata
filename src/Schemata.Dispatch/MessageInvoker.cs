using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Dispatch;

/// <summary>Visits runtime message types and invokes candidates selected by the caller.</summary>
public static class MessageInvoker
{
    /// <summary>Closes the visitor over the runtime type of an in-process or allowlisted message.</summary>
    public static Task<TResult> VisitAsync<TBase, TResult>(
        TBase message, IMessageVisitor<TBase, TResult> visitor, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(message);
        var type = message.GetType();
        return type == typeof(TBase)
            ? visitor.VisitAsync(message, ct)
            : Visitor<TBase, TResult>.Adapters.GetOrAdd(type, static type => Visitor<TBase, TResult>.Close(type))(message, visitor, ct);
    }

    /// <summary>Resolves specific candidates first, adapting general services only when they are not assignable.</summary>
    public static IReadOnlyList<THandler> Resolve<THandler, TGeneral>(
        IServiceProvider services, Func<TGeneral, THandler> adapt)
        where THandler : class where TGeneral : class {
        var result = new List<THandler>();
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var item in services.GetServices<THandler>()) {
            if (seen.Add(item)) result.Add(item);
        }

        if (typeof(THandler) != typeof(TGeneral)) {
            foreach (var item in services.GetServices<TGeneral>()) {
                if (seen.Add(item)) result.Add(item is THandler typed ? typed : adapt(item));
            }
        }

        return result;
    }

    /// <summary>Starts every selected candidate before awaiting completion and reports all failures.</summary>
    public static async Task InvokeAsync<TMessage, THandler>(
        TMessage message, IReadOnlyList<THandler> selected, Func<THandler, TMessage, CancellationToken, Task> invoke,
        CancellationToken ct) {
        var count = selected.Count;
        if (count == 0) return;
        if (count == 1) {
            var task = invoke(selected[0], message, ct);
            try {
                await task;
            } catch {
                if (task.Exception is { InnerExceptions.Count: > 1 } failures) throw failures;
                throw;
            }
            return;
        }

        var tasks = new Task[count];
        for (var i = 0; i < tasks.Length; i++) {
            try {
                tasks[i] = invoke(selected[i], message, ct);
            } catch (Exception ex) {
                tasks[i] = Task.FromException(ex);
            }
        }

        try {
            await Task.WhenAll(tasks);
        } catch {
            var failures = new List<Exception>();
            foreach (var task in tasks) {
                if (task.Exception is { } fault) {
                    failures.AddRange(fault.InnerExceptions);
                } else if (task.IsCanceled) {
                    try {
                        await task;
                    } catch (OperationCanceledException ex) {
                        failures.Add(ex);
                    }
                }
            }

            if (failures.Count == 1) ExceptionDispatchInfo.Throw(failures[0]);
            throw new AggregateException(failures);
        }
    }

    private static class Visitor<TBase, TResult>
    {
        private static readonly MethodInfo Definition = ((Adapter)Visit<TBase>).Method.GetGenericMethodDefinition();

        internal static readonly ConcurrentDictionary<Type, Adapter> Adapters = new();

        internal delegate Task<TResult> Adapter(object message, IMessageVisitor<TBase, TResult> visitor, CancellationToken ct);

        internal static Adapter Close(Type type) => Definition.MakeGenericMethod(type).CreateDelegate<Adapter>();

        private static Task<TResult> Visit<T>(object message, IMessageVisitor<TBase, TResult> visitor, CancellationToken ct)
            where T : TBase => visitor.VisitAsync<T>((T)message, ct);
    }
}
