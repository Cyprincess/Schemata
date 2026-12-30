using System;
using Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Skeleton.Runtime;

/// <summary>
///     Engine-neutral matching of a candidate <see cref="IEventDefinition" /> against an incoming
///     trigger, shared by every flow engine so boundary events, event-based gateway branches, and
///     intermediate catches resolve triggers identically. Timers match by name, kind and time
///     expression. Named correlation and broadcast can address typed declarations without
///     choosing their payload type.
/// </summary>
public static class FlowEventMatcher
{
    /// <summary>Creates a message matching criterion for name-only correlation.</summary>
    public static IEventDefinition MessageNamed(string name) => new NamedMessage { Name = name };

    /// <summary>Creates a signal matching criterion for name-only broadcast.</summary>
    public static IEventDefinition SignalNamed(string name) => new NamedSignal { Name = name };
    /// <summary>
    ///     Determines whether <paramref name="candidate" /> is fired by <paramref name="trigger" />.
    /// </summary>
    /// <param name="candidate">
    ///     The event definition declared on a boundary event, event-based gateway branch, or
    ///     intermediate catch. A <see langword="null" /> candidate never matches.
    /// </param>
    /// <param name="trigger">The incoming trigger definition to match against.</param>
    public static bool Matches(IEventDefinition? candidate, IEventDefinition trigger) {
        if (candidate is null) {
            return false;
        }

        if (ReferenceEquals(candidate, trigger)) {
            return true;
        }

        if (candidate is ErrorDefinition expectedError && trigger is ErrorDefinition actualError) {
            return expectedError.ExceptionType == actualError.ExceptionType
                || string.Equals(expectedError.Name, actualError.Name, StringComparison.Ordinal);
        }

        if (candidate is EscalationDefinition expectedEscalation && trigger is EscalationDefinition actualEscalation) {
            if (expectedEscalation.EscalationCode is null) {
                return true;
            }

            return string.Equals(expectedEscalation.EscalationCode, actualEscalation.EscalationCode, StringComparison.Ordinal);
        }

        if (!string.Equals(candidate.Name, trigger.Name, StringComparison.Ordinal)) {
            return false;
        }

        return (candidate, trigger) switch {
            (TimerDefinition expected, TimerDefinition actual) =>
                expected.TimerType == actual.TimerType && expected.TimeExpression == actual.TimeExpression,
            (Message, NamedMessage) or (Signal, NamedSignal) => true,
            _ => candidate.GetType() == trigger.GetType(),
        };
    }

    private sealed class NamedMessage : Message;
    private sealed class NamedSignal : Signal;
}
