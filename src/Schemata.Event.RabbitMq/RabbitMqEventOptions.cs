using System;
using System.Collections.Generic;

namespace Schemata.Event.RabbitMq;

/// <summary>
///     Topology settings for the RabbitMQ event transport and each named consumer host. Broker
///     connection settings live on <c>RabbitMqConnectionOptions</c> in
///     <c>Schemata.Transport.RabbitMq</c>, which owns the shared connection.
/// </summary>
public class RabbitMqEventOptions
{
    /// <summary>Exchange that publishers write to and consumers bind against.</summary>
    public string ExchangeName { get; set; } = "schemata.events";

    /// <summary>Exchange type (<c>topic</c>, <c>direct</c>, <c>fanout</c>, <c>headers</c>).</summary>
    public string ExchangeType { get; set; } = "topic";

    /// <summary>
    ///     Explicit durable queue name for a consumer group. Required for every consumer
    ///     registration; replicas in one group share the queue name, while separate groups use
    ///     distinct queues.
    /// </summary>
    public string QueueName { get; set; } = string.Empty;

    /// <summary>
    ///     Explicit, nonempty ordinal allowlist of stable event names this consumer group binds and
    ///     accepts. Topic exchanges require exact stable names without wildcard segments.
    /// </summary>
    public ISet<string> EventNames { get; set; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    ///     Number of messages the broker may deliver before the consumer must acknowledge.
    ///     Provides backpressure and prevents a slow handler from starving other consumers.
    /// </summary>
    public ushort PrefetchCount { get; set; } = 16;

    /// <summary>Initial reconnect backoff delay in milliseconds when the consumer session fails.</summary>
    public int ReconnectInitialDelayMs { get; set; } = 1000;

    /// <summary>Maximum reconnect backoff delay in milliseconds when the consumer session fails.</summary>
    public int ReconnectMaxDelayMs { get; set; } = 30_000;

    internal RabbitMqEventOptions Clone() {
        var copy = new RabbitMqEventOptions {
            ExchangeName            = ExchangeName,
            ExchangeType            = ExchangeType,
            QueueName               = QueueName,
            PrefetchCount           = PrefetchCount,
            ReconnectInitialDelayMs = ReconnectInitialDelayMs,
            ReconnectMaxDelayMs     = ReconnectMaxDelayMs,
            EventNames              = EventNames is null ? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(EventNames, StringComparer.Ordinal),
        };
        return copy;
    }
}
