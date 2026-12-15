using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Schemata.Transport.RabbitMq.Runtime;

/// <summary>Opens the broker connection once and hands the same open instance to every caller.</summary>
public sealed class RabbitMqConnectionProvider : IRabbitMqConnectionProvider, IAsyncDisposable
{
    private readonly IConnectionFactory?                 _factory;
    private readonly SemaphoreSlim                       _lock = new(1, 1);
    private readonly IOptions<RabbitMqConnectionOptions> _options;
    private          IConnection?                        _connection;
    private          bool                                _disposed;

    /// <summary>Initializes a provider that connects lazily on the first request.</summary>
    public RabbitMqConnectionProvider(
        IOptions<RabbitMqConnectionOptions> options,
        IConnectionFactory?                 factory = null
    ) {
        _options = options;
        _factory = factory;
    }

    #region IAsyncDisposable Members

    public async ValueTask DisposeAsync() {
        await _lock.WaitAsync();
        try {
            if (Volatile.Read(ref _disposed)) return;
            Volatile.Write(ref _disposed, true);
            if (_connection is { } connection) {
                _connection = null;
                await connection.DisposeAsync();
            }
        } finally {
            _lock.Release();
        }
    }

    #endregion

    #region IRabbitMqConnectionProvider Members

    public async ValueTask<IConnection> GetConnectionAsync(CancellationToken ct = default) {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        if (Volatile.Read(ref _connection) is { IsOpen: true } openConnection) {
            return openConnection;
        }

        await _lock.WaitAsync(ct);
        try {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
            if (_connection is { IsOpen: true } initializedConnection) {
                return initializedConnection;
            }

            if (_connection is { } staleConnection) {
                _connection = null;
                try {
                    await staleConnection.DisposeAsync();
                } catch (Exception ex) {
                    Trace.TraceWarning($"Failed to dispose stale RabbitMQ connection before reconnecting: {ex.Message}");
                }
            }

            var factory       = _factory ?? CreateFactory(_options.Value);
            var newConnection = await factory.CreateConnectionAsync(ct);
            Volatile.Write(ref _connection, newConnection);
            return newConnection;
        } finally {
            _lock.Release();
        }
    }

    #endregion

    private static ConnectionFactory CreateFactory(RabbitMqConnectionOptions options) {
        return new() {
            HostName                   = options.HostName,
            Port                       = options.Port,
            UserName                   = options.UserName,
            Password                   = options.Password,
            VirtualHost                = options.VirtualHost,
            RequestedConnectionTimeout = TimeSpan.FromMilliseconds(options.ConnectionTimeoutMs),
            RequestedHeartbeat         = TimeSpan.FromSeconds(options.HeartbeatSeconds),
            NetworkRecoveryInterval    = TimeSpan.FromMilliseconds(options.NetworkRecoveryIntervalMs),
        };
    }
}
