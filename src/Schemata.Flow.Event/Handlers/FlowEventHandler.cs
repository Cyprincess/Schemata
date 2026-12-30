using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Event.Skeleton;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;

namespace Schemata.Flow.Event.Handlers;

/// <summary>
///     Bridges dynamically matched events to active BPMN message or signal catches by starting
///     <see cref="DeliverMatchedCatchRequest" /> through the local <see cref="IRequestExecutor" />
///     in restored execution scopes.
/// </summary>
public sealed class FlowEventHandler : IEventHandler<IEvent>, IDynamicEventHandler
{
    #region IDynamicEventHandler Members

    public string SubscriptionKind => FlowConstants.EventSubscriptions.Kind;

    #endregion

    #region IEventHandler<IEvent> Members

    public async Task HandleAsync(IEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice,
        CancellationToken ct = default) {
        var groups = GroupMatches(matches);
        if (groups.Count == 0) {
            return;
        }

        var services = advice.ServiceProvider;
        var message = MessageContexts.Capture(services);
        var runner  = services.GetRequiredService<IMessageExecutionScopeRunner>();

        foreach (var (key, elements) in groups) {
            await runner.RunAsync(message, async (sp, token) => {
                var executor = sp.GetRequiredService<IRequestExecutor>();
                var outcome = await executor.StartAsync<DeliverMatchedCatchRequest, SignalDeliveryResult>(
                    new(key.Target, key.EventType, @event, key.Token, elements), sp, token);
                if (outcome.Status == SignalDeliveryStatus.Canceled) {
                    throw new OperationCanceledException(token);
                }

                if (outcome.Status == SignalDeliveryStatus.Failed) {
                    ExceptionDispatchInfo.Capture(outcome.Error
                        ?? new InvalidOperationException($"Matched catch delivery to '{key.Target}' failed.")).Throw();
                }

                return Unit.Value;
            }, ct);
        }
    }

    #endregion

    private static List<(MatchGroupKey Key, HashSet<string> Elements)> GroupMatches(
        IReadOnlyList<EventSubscriptionMatch> subs
    ) {
        var ordered = new List<(MatchGroupKey Key, HashSet<string> Elements)>();
        var index   = new Dictionary<MatchGroupKey, HashSet<string>>();

        foreach (var sub in subs) {
            if (!string.Equals(sub.Kind, FlowConstants.EventSubscriptions.Kind, StringComparison.Ordinal)
             || string.IsNullOrEmpty(sub.Target)
             || string.IsNullOrEmpty(sub.EventType)) {
                continue;
            }

            var normalizedToken = string.IsNullOrEmpty(sub.Token) ? null : sub.Token;
            var key             = new MatchGroupKey(sub.Target, normalizedToken, sub.EventType);
            if (!index.TryGetValue(key, out var elements)) {
                elements = new HashSet<string>(StringComparer.Ordinal);
                index.Add(key, elements);
                ordered.Add((key, elements));
            }

            if (!string.IsNullOrWhiteSpace(sub.Element)) {
                elements.Add(sub.Element);
            }
        }

        return ordered;
    }

    private readonly record struct MatchGroupKey(string Target, string? Token, string EventType);
}
