#nullable enable

using System;
using System.Collections.Generic;
using Schemata.Abstractions.Exceptions;
using Schemata.Actor.Skeleton;
using Schemata.Dispatch;

namespace Schemata.Actor.Scheduling.Runtime;

/// <summary>
///     Declares a bidirectional mapping between a stable reminder payload key and a closed
///     <see cref="IMessage" /> CLR type.
/// </summary>
public sealed class ActorReminderMessageRegistration
{
    /// <summary>Creates a reminder payload mapping binding <paramref name="key" /> to <paramref name="messageType" />.</summary>
    public ActorReminderMessageRegistration(string key, Type messageType) {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(messageType);
        if (messageType.IsAbstract || messageType.IsInterface || messageType.IsGenericTypeDefinition
         || !typeof(IMessage).IsAssignableFrom(messageType)) {
            throw new ArgumentException(
                $"Reminder message type '{messageType.FullName}' must be a concrete closed type implementing {nameof(IMessage)}.",
                nameof(messageType));
        }

        Key         = key;
        MessageType = messageType;
    }

    /// <summary>Stable key persisted in scheduled reminder job variables.</summary>
    public string Key { get; }

    /// <summary>Closed CLR message type encoded and decoded for <see cref="Key" />.</summary>
    public Type MessageType { get; }
}

/// <summary>
///     Bidirectional lookup between registered reminder message keys and closed CLR types.
///     Rejects conflicting key-to-type or type-to-key bindings at startup.
/// </summary>
public sealed class ActorReminderMessageRegistry
{
    private readonly Dictionary<string, Type> _byKey  = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, string> _byType = new();

    /// <summary>Builds the registry from all registered <see cref="ActorReminderMessageRegistration" /> entries.</summary>
    public ActorReminderMessageRegistry(IEnumerable<ActorReminderMessageRegistration> registrations) {
        ArgumentNullException.ThrowIfNull(registrations);

        foreach (var registration in registrations) {
            if (_byKey.TryGetValue(registration.Key, out var existingType)) {
                EnsureSameType(registration.Key, existingType, registration.MessageType);
                continue;
            }

            if (_byType.TryGetValue(registration.MessageType, out var existingKey)) {
                EnsureSameKey(existingKey, registration.Key, registration.MessageType);
            }

            _byKey.Add(registration.Key, registration.MessageType);
            _byType.Add(registration.MessageType, registration.Key);
        }
    }

    internal static bool IsDuplicateOrThrow(ActorReminderMessageRegistration existing, ActorReminderMessageRegistration candidate) {
        if (string.Equals(existing.Key, candidate.Key, StringComparison.Ordinal)) {
            EnsureSameType(candidate.Key, existing.MessageType, candidate.MessageType);
            return true;
        }

        if (existing.MessageType == candidate.MessageType) {
            EnsureSameKey(existing.Key, candidate.Key, candidate.MessageType);
        }

        return false;
    }

    private static void EnsureSameType(string key, Type existingType, Type candidateType) {
        if (existingType != candidateType) {
            throw new InvalidOperationException(
                $"Actor reminder message key '{key}' is already registered for '{existingType.FullName}'.");
        }
    }

    private static void EnsureSameKey(string existingKey, string candidateKey, Type messageType) {
        if (!string.Equals(existingKey, candidateKey, StringComparison.Ordinal)) {
            throw new InvalidOperationException(
                $"Actor reminder message type '{messageType.FullName}' is already registered under key '{existingKey}'.");
        }
    }

    /// <summary>Resolves the registered stable key for <paramref name="messageType" />.</summary>
    public string ResolveKey(Type messageType) {
        ArgumentNullException.ThrowIfNull(messageType);
        if (_byType.TryGetValue(messageType, out var key)) {
            return key;
        }

        throw new FailedPreconditionException(
            ActorResources.ACTOR_REMINDER_PAYLOAD_TYPE_UNRESOLVED,
            new Dictionary<string, string?> { ["type"] = messageType.FullName });
    }

    /// <summary>Resolves the registered closed CLR type for <paramref name="key" />.</summary>
    public Type ResolveType(string key) {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (_byKey.TryGetValue(key, out var type)) {
            return type;
        }

        throw new FailedPreconditionException(
            ActorResources.ACTOR_REMINDER_PAYLOAD_TYPE_UNRESOLVED,
            new Dictionary<string, string?> { ["type"] = key });
    }
}
