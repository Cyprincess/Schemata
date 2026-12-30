using System;
using System.Collections.Generic;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Utilities;

namespace Schemata.Flow.Skeleton.Runtime;

/// <summary>Shared flow resolution for external catches and condition evaluation.</summary>
public static class FlowResolver
{
    /// <summary>Enumerates the direct, gateway or boundary catches exposed by a live token.</summary>
    public static IEnumerable<FlowEvent> ExternalCatches(ProcessDefinition definition, SchemataProcessToken token) {
        if (token.State is not { } state || !TokenStates.Live.Contains(state)) {
            yield break;
        }

        if (!string.IsNullOrEmpty(token.WaitingAtName)) {
            switch (definition.FindElementByName(token.WaitingAtName)) {
                case FlowEvent { Position: EventPosition.IntermediateCatch } caught:
                    yield return caught;
                    break;
                case EventBasedGateway gateway:
                    foreach (var flow in definition.Outgoing(gateway)) {
                        if (flow.Target is FlowEvent { Position: EventPosition.IntermediateCatch } candidate) {
                            yield return candidate;
                        }
                    }
                    break;
            }

            yield break;
        }

        if (state != "Active" || definition.FindElementByName(token.StateName) is not Activity host) {
            yield break;
        }

        foreach (var element in definition.AllElements) {
            if (element is FlowEvent { Position: EventPosition.Boundary } caught && ReferenceEquals(caught.AttachedTo, host)) {
                yield return caught;
            }
        }
    }

    /// <summary>
    ///     Builds a condition-evaluation context for the supplied token.
    ///     <paramref name="execution" /> carries the scoped services of the current flow execution,
    ///     shared by condition contexts, task contexts, and advisors.
    /// </summary>
    public static FlowConditionContext BuildConditionContext(
        ProcessDefinition             definition,
        SchemataProcessToken          token,
        string?                       currentStateName,
        FlowExecutionContext          execution
    ) {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(execution);

        return new() {
            Definition   = definition,
            Token        = TokenSnapshotFactory.From(token),
            CurrentState = currentStateName ?? string.Empty,
            Execution    = execution,
        };
    }
}
