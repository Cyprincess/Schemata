#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Advice;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;

namespace Schemata.Event.Foundation.Runtime;

/// <summary>Applies the consumption policy and reports the ordered outcome before transport settlement.</summary>
public static class EventConsumption
{
    /// <summary>Runs advisors, dispatches handlers, then notifies all consumption observers in order.</summary>
    /// <param name="services">The owned event execution scope's provider.</param>
    /// <param name="context">The event and its outcome.</param>
    /// <param name="dispatch">Dispatches the selected handlers, returning false for an orphan event.</param>
    /// <param name="observers">The observers for this event execution.</param>
    /// <param name="ct">The effective event execution cancellation token.</param>
    public static async Task RunAsync(IServiceProvider services, EventContext context, Func<Task<bool>> dispatch,
        IEnumerable<IEventLifecycleObserver> observers, CancellationToken ct) {
        try {
            switch (await Advisor.For<IEventConsumeAdvisor>().RunAsync(new AdviceContext(services), context, ct)) {
                case AdviseResult.Continue:
                    if (!await dispatch()) return;
                    context.Result = true;
                    break;
                case AdviseResult.Handle:
                    context.Result ??= true;
                    break;
                case AdviseResult.Block:
                default:
                    context.Exception = new InvalidOperationException("Event consume blocked by advisor.");
                    break;
            }
        } catch (Exception error) {
            context.Exception ??= error;
        }

        List<Exception>? failures = context.Exception is { } initial ? [initial] : null;
        foreach (var observer in observers.OrderBy(observer => observer.Order)) {
            try {
                await observer.OnConsumedAsync(context, ct);
            } catch (Exception error) {
                (failures ??= []).Add(error);
                context.Exception ??= error;
            }
        }

        if (failures is { Count: 1 }) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is { Count: > 1 }) throw new AggregateException(failures);
    }
}
