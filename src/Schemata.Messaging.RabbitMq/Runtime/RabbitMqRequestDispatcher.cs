using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Messaging.Skeleton;

namespace Schemata.Messaging.RabbitMq.Runtime;

/// <summary>
///     Scoped request dispatcher facade that captures ambient <see cref="MessageContext" /> in the
///     caller's DI scope and sends over the shared singleton <see cref="RabbitMqRequestTransport" />.
/// </summary>
internal sealed class RabbitMqRequestDispatcher : ICommandDispatcher, IQueryDispatcher
{
    private readonly IServiceProvider?        _services;
    private readonly RabbitMqRequestTransport _transport;

    public RabbitMqRequestDispatcher(
        RabbitMqRequestTransport transport,
        IServiceProvider?        services = null
    ) {
        _transport = transport;
        _services  = services;
    }

    #region IRequestDispatcher Members

    public Task<TResponse> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
        where TRequest : IRequest<TResponse> {
        if (ResponseShape<TResponse>.IsStream) {
            throw new NotSupportedException("RabbitMQ request streaming is not supported.");
        }

        // Capture runs synchronously in the caller's scope before crossing onto the singleton
        // broker transport, preserving scoped context (such as tenant identity).
        var context = _services is null ? null : MessageContexts.Capture(_services);
        return _transport.SendAsync<TRequest, TResponse>(request, context, ct);
    }

    #endregion

    #region ICommandDispatcher Members

    /// <inheritdoc cref="ICommandDispatcher.SendAsync{TCommand}" />
    public Task SendAsync<TCommand>(TCommand command, CancellationToken ct = default)
        where TCommand : ICommand
        => SendAsync<TCommand, Unit>(command, ct);

    #endregion

    private static class ResponseShape<TResponse>
    {
        internal static readonly bool IsStream = IsSequence(typeof(TResponse)) || typeof(TResponse).GetInterfaces().Any(IsSequence);
        private static bool IsSequence(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>);
    }
}
