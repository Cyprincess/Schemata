using System;
using System.Collections.Generic;
using System.Linq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Foundation.Handlers;

internal sealed record FlowTrigger(string Name, string Kind, string? Matcher = null, TimerType? TimerType = null)
    : IEventDefinition
{
    string? IDescriptive.DisplayName { get; set; }
    Dictionary<string, string?>? IDescriptive.DisplayNames { get; set; }
    string? IDescriptive.Description { get; set; }
    Dictionary<string, string?>? IDescriptive.Descriptions { get; set; }

    internal static FlowTrigger Describe(IEventDefinition trigger) =>
        DescribeKnown(trigger) ?? throw new InvalidArgumentException("Unsupported Flow event trigger.");

    private static FlowTrigger? DescribeKnown(IEventDefinition trigger) => trigger switch {
        FlowTrigger descriptor => descriptor,
        Message                => new(trigger.Name, "message", trigger.GetType().AssemblyQualifiedName),
        Signal                 => new(trigger.Name, "signal", trigger.GetType().AssemblyQualifiedName),
        ErrorDefinition error  => new(trigger.Name, "error", error.ExceptionType?.AssemblyQualifiedName),
        EscalationDefinition e => new(trigger.Name, "escalation", e.EscalationCode),
        TimerDefinition timer  => new(trigger.Name, "timer", timer.TimeExpression, timer.TimerType),
        ConditionalDefinition  => new(trigger.Name, "conditional"),
        CompensationDefinition => new(trigger.Name, "compensation"),
        CancelDefinition       => new(trigger.Name, "cancel"),
        LinkDefinition         => new(trigger.Name, "link"),
        NoneDefinition         => new(trigger.Name, "none"),
        _                     => null,
    };

    internal IEventDefinition ResolveCriterion(ProcessDefinition definition) {
        IEnumerable<IEventDefinition> declared = Kind switch {
            "message"    => definition.Messages,
            "signal"     => definition.Signals,
            "error"      => definition.Errors,
            "escalation" => definition.Escalations,
            _            => [],
        };
        var inline = definition.AllElements.OfType<FlowEvent>().Select(static @event => @event.Definition).OfType<IEventDefinition>();
        foreach (var candidate in declared.Concat(inline)) {
            if (candidate.Name == Name && DescribeKnown(candidate) is { } expected
             && expected.Kind == Kind && expected.Matcher == Matcher && expected.TimerType == TimerType) {
                return candidate;
            }
        }

        throw new InvalidArgumentException("The trigger does not match the target process definition.");
    }
}
