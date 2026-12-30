using System;
using System.Collections.Generic;

namespace Schemata.Dispatch.RabbitMq;

/// <summary>Broker topology, timeouts, concurrency limits, and trust-domain isolation for request dispatch.</summary>
public class RabbitMqRequestOptions
{
    /// <summary>
    ///     Explicit service identifier shared identically by senders and receivers in the same
    ///     trust domain to isolate Data Protection purposes. Required for remote dispatch.
    /// </summary>
    public string ServiceName { get; set; } = string.Empty;

    /// <summary>Maximum permitted protected envelope length in bytes before unprotecting.</summary>
    public int MaxEnvelopeBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>Exchange the requests are routed through.</summary>
    public string ExchangeName { get; set; } = "schemata.requests";

    /// <summary>Exchange type. Direct routing keyed by the registered wire name.</summary>
    public string ExchangeType { get; set; } = "direct";

    /// <summary>Queue the consumer side reads requests from. Empty disables the consumer.</summary>
    public string QueueName { get; set; } = string.Empty;

    /// <summary>
    ///     Optional explicit subset of registered contract names owned by this consumer's queue.
    ///     When empty, the consumer binds all public contracts in <see cref="RequestContracts.All" />.
    /// </summary>
    public ISet<string> ConsumerContracts { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>How long a caller waits for a reply before the request fails.</summary>
    public int RequestTimeoutMs { get; set; } = 30_000;

    /// <summary>Number of unacknowledged requests the consumer processes concurrently.</summary>
    public ushort PrefetchCount { get; set; } = 16;

    /// <summary>Maximum number of concurrent in-flight unary requests per dispatcher session.</summary>
    public int MaxInFlight { get; set; } = 32;

    /// <summary>Initial reconnect backoff delay in milliseconds when the consumer session fails.</summary>
    public int ReconnectInitialDelayMs { get; set; } = 1000;

    /// <summary>Maximum reconnect backoff delay in milliseconds when the consumer session fails.</summary>
    public int ReconnectMaxDelayMs { get; set; } = 30_000;
}
