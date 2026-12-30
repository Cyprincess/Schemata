using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Advice;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;

namespace Schemata.Event.Foundation.Runtime;

/// <summary>
///     Unified <see cref="IEventBus" /> coordinating publish advice, lifecycle observation, and
///     handoff to the selected <see cref="IEventTransport" /> inside one restored message scope.
/// </summary>
public sealed class EventBus(IServiceProvider services) : IEventBus
{
    private static readonly IReadOnlyDictionary<string, string> EmptyCorrelation =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal));

    #region IEventBus Members

    public Task PublishAsync<TEvent>(TEvent @event, CancellationToken ct = default)
        where TEvent : IEvent {
        return PublishCoreAsync(@event, null, null, ct);
    }

    public Task PublishAsync<TEvent>(TEvent @event, IReadOnlyDictionary<string, string> correlation, CancellationToken ct = default)
        where TEvent : IEvent {
        return PublishCoreAsync(@event, null, correlation, ct);
    }

    public Task PublishAsync<TEvent>(TEvent @event, object sourceEntity, CancellationToken ct = default)
        where TEvent : IEvent {
        var source = EventSourceContract.Capture(sourceEntity);
        return PublishCoreAsync(@event, source, null, ct);
    }

    public Task PublishAsync<TEvent>(
        TEvent                              @event,
        object                              sourceEntity,
        IReadOnlyDictionary<string, string> correlation,
        CancellationToken                   ct = default
    )
        where TEvent : IEvent {
        var source = EventSourceContract.Capture(sourceEntity);
        return PublishCoreAsync(@event, source, correlation, ct);
    }

    #endregion

    private async Task PublishCoreAsync<TEvent>(
        TEvent                               @event,
        EventSourceSnapshot?                 source,
        IReadOnlyDictionary<string, string>? correlation,
        CancellationToken                    ct
    )
        where TEvent : IEvent {
        ArgumentNullException.ThrowIfNull(@event);

        var copiedCorrelation = CopyCorrelation(correlation);
        var message           = MessageContexts.Capture(services);
        var runner            = services.GetRequiredService<IMessageExecutionScopeRunner>();
        var confirmation      = new EventPublishConfirmation();
        var eventId           = Guid.NewGuid().ToString("N");

        Exception? workError = null;
        try {
            await runner.RunAsync(message, async (provider, token) => {
                try {
                    await PublishInScopeAsync(provider, token);
                    return Unit.Value;
                } catch (Exception error) {
                    workError = error;
                    throw;
                }
            }, ct);
        } catch (Exception error) {
            var primary = error;
            IReadOnlyList<Exception>? failures = null;
            if (workError is not null && error is AggregateException { InnerExceptions.Count: > 1 } aggregate
             && ReferenceEquals(aggregate.InnerExceptions[0], workError)) {
                primary = workError;
                failures = aggregate.InnerExceptions;
            }

            var classified = primary is EventPublishException publication && publication.EventId == eventId
                ? publication
                : null;
            var status = confirmation.IsConfirmed ? EventPublishStatus.Confirmed : classified?.Status;
            if (failures is null && (status is null || classified?.Status == status)) {
                throw;
            }

            var cause = classified?.InnerException ?? primary;
            if (failures is not null) {
                var ordered = new List<Exception>(failures.Count);
                AppendExceptions(ordered, cause);
                for (var i = 1; i < failures.Count; i++) {
                    AppendExceptions(ordered, failures[i]);
                }
                cause = new AggregateException(ordered);
            }

            if (status is { } outcome) {
                throw new EventPublishException(outcome, eventId, cause);
            }

            ExceptionDispatchInfo.Capture(cause).Throw();
        }

        async Task PublishInScopeAsync(IServiceProvider provider, CancellationToken token) {
            var actualType = @event.GetType();
            var registry   = provider.GetService<IEventTypeRegistry>();
            var eventType  = registry?.GetName(actualType);
            var context    = new EventContext(@event, eventType, eventId, copiedCorrelation, source, () => {
                var serializer = provider.GetService<IOptions<JsonSerializerOptions>>()?.Value ?? SchemataJson.Default;
                return JsonSerializer.SerializeToUtf8Bytes(@event, actualType, serializer);
            });

            var advice = new AdviceContext(provider);
            switch (await Advisor.For<IEventPublishAdvisor>().RunAsync(advice, context, token)) {
                case AdviseResult.Continue:
                    break;
                case AdviseResult.Handle:
                    return;
                case AdviseResult.Block:
                default:
                    throw new InvalidOperationException("Event publish blocked by advisor.");
            }

            var observers = provider.GetServices<IEventLifecycleObserver>().ToList();
            foreach (var observer in observers) {
                await observer.OnPublishedAsync(context, token);
            }

            var transport = provider.GetRequiredService<IEventTransport>();
            Exception? firstError = null;
            List<Exception>? errors = null;
            try {
                await transport.PublishAsync(context, message, provider, confirmation, token);
            } catch (Exception error) when (confirmation.IsConfirmed) {
                firstError = error;
            }

            if (!confirmation.IsConfirmed) return;

            foreach (var observer in observers.OrderBy(observer => observer.Order)) {
                try {
                    await observer.OnDeliveredAsync(context, token);
                } catch (Exception error) {
                    if (firstError is null) {
                        firstError = error;
                        continue;
                    }

                    if (errors is null) {
                        errors = [];
                        AppendExceptions(errors, firstError is EventPublishException publish && publish.EventId == eventId
                            ? publish.InnerException ?? publish
                            : firstError);
                    }
                    AppendExceptions(errors, error);
                }
            }

            if (errors is not null) throw new AggregateException(errors);
            if (firstError is not null) ExceptionDispatchInfo.Capture(firstError).Throw();
        }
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

    private static IReadOnlyDictionary<string, string> CopyCorrelation(IReadOnlyDictionary<string, string>? correlation) {
        if (correlation is not { Count: > 0 }) {
            return EmptyCorrelation;
        }

        var copy = new Dictionary<string, string>(correlation.Count, StringComparer.Ordinal);
        foreach (var (key, value) in correlation) {
            copy[key] = value;
        }

        return new ReadOnlyDictionary<string, string>(copy);
    }
}
