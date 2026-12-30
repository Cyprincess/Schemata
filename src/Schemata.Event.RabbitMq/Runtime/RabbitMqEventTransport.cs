using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Schemata.Dispatch;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Transport.RabbitMq;

namespace Schemata.Event.RabbitMq.Runtime;

/// <summary>
///     RabbitMQ <see cref="IEventTransport" /> publishing persistent, mandatory JSON messages with
///     publisher confirmations enabled.
/// </summary>
public sealed class RabbitMqEventTransport(
    RabbitMqEventOptions        options,
    IRabbitMqConnectionProvider connections
) : IEventTransport
{
    public async Task PublishAsync(
        EventContext             context,
        MessageContext           message,
        IServiceProvider         services,
        EventPublishConfirmation confirmation,
        CancellationToken        ct = default
    ) {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(confirmation);

        if (context.Event is null) {
            throw new InvalidOperationException("RabbitMQ publication requires a non-null event instance.");
        }

        if (string.IsNullOrWhiteSpace(context.EventId)) {
            throw new InvalidOperationException("RabbitMQ publication requires a non-empty EventId.");
        }

        var registry   = services.GetRequiredService<IEventTypeRegistry>();
        var routingKey = registry.RequireName(context.Event.GetType());
        var body       = context.GetPayload();

        ct.ThrowIfCancellationRequested();

        var props = new BasicProperties {
            ContentType  = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            MessageId    = context.EventId,
            Type         = routingKey,
            Headers      = WriteHeaders(message.Items, context.Correlation, context.Source),
        };

        var connection = await connections.GetConnectionAsync(ct);
        var channel    = await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true),
            ct);

        Exception? failure = null;
        EventPublishStatus? status = null;
        try {
            await channel.ExchangeDeclareAsync(options.ExchangeName, options.ExchangeType, durable: true, cancellationToken: ct);
            ct.ThrowIfCancellationRequested();
        } catch (Exception error) {
            failure = error;
        }

        if (failure is null) {
            try {
                await channel.BasicPublishAsync(
                    exchange: options.ExchangeName,
                    routingKey: routingKey,
                    mandatory: true,
                    basicProperties: props,
                    body: body,
                    cancellationToken: ct);
                confirmation.Confirm();
            } catch (PublishException error) {
                status = error.IsReturn ? EventPublishStatus.Unroutable : EventPublishStatus.BrokerRejected;
                failure = error;
            } catch (Exception error) {
                status = EventPublishStatus.Unknown;
                failure = error;
            }
        }

        try {
            await channel.DisposeAsync();
        } catch (Exception cleanup) {
            failure = failure is null ? cleanup : new AggregateException(failure, cleanup);
        }

        if (failure is not null) {
            if (status is { } outcome) throw new EventPublishException(outcome, context.EventId, failure);
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
    private static IDictionary<string, object?>? WriteHeaders(
        IReadOnlyDictionary<string, string?> items,
        IReadOnlyDictionary<string, string>? correlation,
        EventSourceSnapshot?                 source
    ) {
        var headers = MessageContextHeaders.Write(items);
        if ((correlation is null || correlation.Count == 0) && source is null) {
            return headers;
        }

        headers ??= new Dictionary<string, object?>(StringComparer.Ordinal);
        EventCorrelationHeaders.Write(headers, correlation, source);
        return headers;
    }
}
