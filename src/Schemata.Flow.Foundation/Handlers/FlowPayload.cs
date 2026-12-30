using System;
using System.Collections.Generic;
using System.Text.Json;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;

namespace Schemata.Flow.Foundation.Handlers;

/// <summary>Converts transport payloads into the shapes Flow task bodies and triggers consume.</summary>
internal static class FlowPayload
{
    internal static (FlowTriggerTarget Target, object? Payload)[] Bind(
        IReadOnlyList<FlowTriggerTarget> targets, IEventDefinition trigger, object? payload, JsonSerializerOptions options, bool rawString
    ) {
        var deliveries = new (FlowTriggerTarget, object?)[targets.Count];
        var firstType = PayloadType(targets[0].Definition);
        var firstValue = BindValue(firstType, targets[0].Definition);
        deliveries[0] = (targets[0], firstValue);

        Dictionary<Type, object?>? otherValues = null;
        for (var i = 1; i < targets.Count; i++) {
            var target = targets[i];
            var type = PayloadType(target.Definition);
            object? value;
            if (type == firstType) {
                value = firstValue;
            } else if (type is null) {
                value = BindValue(null, target.Definition);
            } else if (!(otherValues ??= []).TryGetValue(type, out value)) {
                value = BindValue(type, target.Definition);
                otherValues.Add(type, value);
            }

            deliveries[i] = (target, value);
        }
        return deliveries;

        Type? PayloadType(IEventDefinition declaration) => declaration switch {
            Message message => message.PayloadType,
            Signal signal => signal.PayloadType,
            _ => (trigger as ErrorDefinition)?.ExceptionType,
        };

        object? BindValue(Type? type, IEventDefinition declaration) {
            var value = Deserialize(payload, type, options, rawString);
            if (type is not null && declaration is (Message or Signal)
             && (value is null ? type.IsValueType && Nullable.GetUnderlyingType(type) is null : !type.IsInstanceOfType(value))) {
                throw new InvalidArgumentException(SchemataResources.INVALID_PAYLOAD);
            }

            return value;
        }
    }

    private static object? Deserialize(object? payload, Type? type, JsonSerializerOptions options, bool rawString) {
        if (payload is Typed typed) {
            return typed.Value;
        }

        try {
            if (payload is JsonPayload remote) {
                if (type is null || !string.Equals(
                        (Nullable.GetUnderlyingType(type) ?? type).AssemblyQualifiedName, remote.TypeIdentity, StringComparison.Ordinal)) {
                    throw new InvalidArgumentException(SchemataResources.INVALID_PAYLOAD);
                }

                return remote.Data.Deserialize(type, FlowWireJson.Options);
            }

            if (!rawString || payload is not string text) {
                return payload;
            }

            if (string.IsNullOrEmpty(text)) {
                return null;
            }

            if (type is null) {
                throw new InvalidArgumentException(SchemataResources.INVALID_PAYLOAD);
            }

            return JsonSerializer.Deserialize(text, type, options);
        } catch (JsonException) {
            throw new InvalidArgumentException(SchemataResources.INVALID_PAYLOAD);
        }
    }

    internal static object? Preserve(object? payload) {
        return payload is string ? new Typed(payload) : payload;
    }

    internal sealed record Typed(object Value);

    internal sealed record JsonPayload(string TypeIdentity, JsonElement Data);
}
