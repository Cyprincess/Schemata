using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Advice;
using Schemata.Dispatch;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;

namespace Schemata.Event.Foundation.Runtime;

/// <summary>
///     Stateless event consumption coordinator enforcing dynamic matching, consumption advice,
///     typed-then-general candidate selection, and ordered lifecycle observation.
/// </summary>
public sealed class EventConsumer
{
    /// <summary>Consumes <paramref name="context" /> within <paramref name="scope" /> using the restored scope's <paramref name="services" />.</summary>
    public async Task<EventConsumption> ConsumeAsync(
        EventContext          context,
        EventConsumptionScope scope,
        IServiceProvider      services,
        CancellationToken     ct = default
    ) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(services);

        var        status  = EventConsumptionStatus.Processed;
        Exception? failure = null;

        try {
            if (context.Event is null || string.IsNullOrWhiteSpace(context.EventId)) {
                status  = EventConsumptionStatus.Rejected;
                failure = new InvalidOperationException("Event consumption requires a valid event instance and identity.");
            } else if (context.EventType is { } name
                    && (string.IsNullOrWhiteSpace(name)
                     || services.GetRequiredService<IEventTypeRegistry>().Resolve(name) != context.Event.GetType())) {
                status  = EventConsumptionStatus.Rejected;
                failure = new InvalidOperationException($"Event instance does not match the registered contract '{name}'.");
            } else {
                var advice = new AdviceContext(services);
                IReadOnlyList<EventSubscriptionMatch> matches = Array.Empty<EventSubscriptionMatch>();
                if (scope.SubscriptionKinds.Count > 0) {
                    var eventType = context.EventType
                        ?? services.GetRequiredService<IEventTypeRegistry>().RequireName(context.Event.GetType());
                    var source = services.GetRequiredService<IEventSubscriptionSource>();
                    matches = await source.MatchAsync(scope, eventType, context.Correlation, ct);
                }

                var decision = await Advisor.For<IEventConsumeAdvisor>().RunAsync(advice, context, matches, ct);
                switch (decision) {
                    case AdviseResult.Continue:
                        var visitor = new ConsumptionVisitor(advice, matches);
                        var invoked = await MessageInvoker.VisitAsync<IEvent, bool>(context.Event, visitor, ct);
                        status = invoked ? EventConsumptionStatus.Processed : EventConsumptionStatus.Ignored;
                        break;
                    case AdviseResult.Handle:
                        status = EventConsumptionStatus.Handled;
                        break;
                    case AdviseResult.Block:
                    default:
                        status  = EventConsumptionStatus.Rejected;
                        failure = new InvalidOperationException("Event consume blocked by advisor.");
                        break;
                }
            }
        } catch (Exception error) {
            status  = EventConsumptionStatus.Failed;
            failure = error;
        }

        return await FinalizeAsync(context, new(status, scope.Name, failure), services, ct);
    }

    /// <summary>
    ///     Runs ordered consumption finalization for a provider-supplied terminal outcome (such as an
    ///     out-of-scope ignored event or a contract/payload rejection) without running advice or handlers.
    /// </summary>
    public Task<EventConsumption> ObserveAsync(
        EventContext      context,
        EventConsumption  result,
        IServiceProvider  services,
        CancellationToken ct = default
    ) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(services);

        return FinalizeAsync(context, result, services, ct);
    }

    private static async Task<EventConsumption> FinalizeAsync(
        EventContext      context,
        EventConsumption  result,
        IServiceProvider  services,
        CancellationToken ct
    ) {
        List<Exception>? failures = null;
        var current   = result;
        var observers = services.GetServices<IEventLifecycleObserver>().OrderBy(observer => observer.Order);
        foreach (var observer in observers) {
            try {
                await observer.OnConsumedAsync(context, current, ct);
            } catch (Exception error) {
                var combined = error;
                if (current.Error is { } previous) {
                    if (failures is null) {
                        failures = [];
                        AppendExceptions(failures, previous);
                    }

                    AppendExceptions(failures, error);
                    combined = new AggregateException(failures);
                }

                current = new(EventConsumptionStatus.Failed, result.Group, combined);
            }
        }

        if (current.Error is { } failure) {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return current;
    }

    private static void AppendExceptions(List<Exception> target, Exception error) {
        if (error is AggregateException { InnerExceptions.Count: > 0 } aggregate) {
            foreach (var inner in aggregate.InnerExceptions) {
                AppendExceptions(target, inner);
            }
        } else {
            target.Add(error);
        }
    }

    private sealed class ConsumptionVisitor(
        AdviceContext                         advice,
        IReadOnlyList<EventSubscriptionMatch> matches
    ) : IMessageVisitor<IEvent, bool>
    {
        public async Task<bool> VisitAsync<T>(T message, CancellationToken ct)
            where T : IEvent {
            var services = advice.ServiceProvider;
            var candidates = MessageInvoker.Resolve<IEventHandler<T>, IEventHandler<IEvent>>(
                services,
                static general => new BoxedGeneral<T>(general));

            HashSet<string>? matchedKinds = null;
            if (matches.Count > 0) {
                matchedKinds = new(StringComparer.Ordinal);
                foreach (var match in matches) {
                    if (!string.IsNullOrWhiteSpace(match.Kind)) {
                        matchedKinds.Add(match.Kind);
                    }
                }
            }

            HashSet<string>? satisfiedKinds = matchedKinds is not null ? new(StringComparer.Ordinal) : null;
            var              eligible       = new List<IEventHandler<T>>(candidates.Count);

            foreach (var candidate in candidates) {
                var dynamicKind = GetDynamicKind(candidate);
                if (dynamicKind is null) {
                    eligible.Add(candidate);
                    continue;
                }

                if (matchedKinds is not null && matchedKinds.Contains(dynamicKind)) {
                    satisfiedKinds?.Add(dynamicKind);
                    eligible.Add(candidate);
                }
            }

            if (matchedKinds is not null) {
                foreach (var kind in matchedKinds) {
                    if (satisfiedKinds is null || !satisfiedKinds.Contains(kind)) {
                        throw new InvalidOperationException(
                            $"No dynamic event handler is registered for matched subscription kind '{kind}'.");
                    }
                }
            }

            if (eligible.Count == 0) {
                return false;
            }

            var routing = services.GetService<IEventTypeRegistry>()?.GetRouting(typeof(T)) ?? EventRouting.Broadcast;
            IReadOnlyList<IEventHandler<T>> selected = routing == EventRouting.CompetingConsumers
                ? [eligible[0]]
                : eligible;

            await MessageInvoker.InvokeAsync(
                message,
                selected,
                (handler, ev, token) => handler.HandleAsync(ev, matches, advice, token),
                ct);

            return true;
        }

        private static string? GetDynamicKind<T>(IEventHandler<T> handler)
            where T : IEvent {
            object target = handler is BoxedGeneral<T> boxed ? boxed.Inner : handler;
            return target is IDynamicEventHandler dynamicHandler ? dynamicHandler.SubscriptionKind : null;
        }
    }

    private sealed class BoxedGeneral<T>(IEventHandler<IEvent> inner) : IEventHandler<T>
        where T : IEvent
    {
        internal IEventHandler<IEvent> Inner => inner;

        public Task HandleAsync(T @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice,
            CancellationToken ct = default) {
            return inner.HandleAsync(@event, matches, advice, ct);
        }
    }
}
