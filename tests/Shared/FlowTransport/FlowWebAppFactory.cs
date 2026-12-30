using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Schemata.Abstractions.Advisors;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Flow.Skeleton.Entities;

namespace Schemata.Tests.FlowTransport;

public enum FlowDispatchMode
{
    Default,
    RabbitMqAfter,
}

internal sealed class ForbidFlowClientWriteAdvisor<TEntity>
    : IRepositoryAddAdvisor<TEntity>,
      IRepositoryUpdateAdvisor<TEntity>,
      IRepositoryRemoveAdvisor<TEntity>
    where TEntity : class
{
    public int Order => int.MinValue;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext        context,
        IRepository<TEntity> repository,
        TEntity              entity,
        MutationOptions      options,
        CancellationToken    ct = default
    ) => throw new InvalidOperationException($"Client container must not write '{typeof(TEntity).Name}'.");
}

public class FlowWebAppFactory : BrokerWebAppFactory<Program>
{
    private readonly FlowDispatchMode                _mode;
    private readonly Action<IServiceCollection>?     _clientConfigure;
    private readonly Action<IServiceCollection>?     _workerConfigure;
    private readonly Action<RabbitMqRequestOptions>? _rabbitOptions;
    private readonly bool                            _isWorker;
    private readonly BrokerPair?                     _externalBroker;

    public FlowWebAppFactory()
        : this(FlowDispatchMode.Default, null, null, null, false, null) { }

    internal FlowWebAppFactory(
        FlowDispatchMode                mode,
        Action<IServiceCollection>?     clientConfigure = null,
        Action<IServiceCollection>?     workerConfigure = null,
        Action<RabbitMqRequestOptions>? rabbitOptions   = null
    ) : this(mode, clientConfigure, workerConfigure, rabbitOptions, false, null) { }

    private FlowWebAppFactory(
        FlowDispatchMode                mode,
        Action<IServiceCollection>?     clientConfigure,
        Action<IServiceCollection>?     workerConfigure,
        Action<RabbitMqRequestOptions>? rabbitOptions,
        bool                            isWorker,
        BrokerPair?                     externalBroker
    ) {
        _mode            = mode;
        _clientConfigure = clientConfigure;
        _workerConfigure = workerConfigure;
        _rabbitOptions   = rabbitOptions;
        _isWorker        = isWorker;
        _externalBroker  = externalBroker;
    }

    internal BrokerPair? Broker => OwnedBroker ?? _externalBroker;

    public IServiceProvider ExecutionServices {
        get {
            _ = Server;
            return Worker?.Services ?? Services;
        }
    }

    public bool IsRemote => _mode != FlowDispatchMode.Default;

    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment("Testing");
        builder.UseContentRoot(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!);

        var dbName = _isWorker ? $"flow-transport-worker-{Guid.NewGuid():n}" : $"flow-transport-client-{Guid.NewGuid():n}";
        var cs     = $"Data Source={dbName};Mode=Memory;Cache=Shared;Default Timeout=30";
        var keepAlive = Own(new SqliteConnection(cs));
        keepAlive.Open();
        builder.UseSetting("SqliteConnectionString", cs);

        if (_mode != FlowDispatchMode.Default && !_isWorker) {
            var broker = OwnedBroker = Own(new BrokerPair($"flow-transport-{Guid.NewGuid():n}", "flow-transport-requests", autoForward: true));
            builder.UseSetting("Test:DispatchClient", "true");
            builder.ConfigureServices(services => {
                broker.ConfigureClient(services, _rabbitOptions);
                DisableClientWrites(services);
                _clientConfigure?.Invoke(services);
            });
            return;
        }

        if (_isWorker && _externalBroker is not null) {
            builder.ConfigureServices(services => {
                _externalBroker.ConfigureWorker(services, _rabbitOptions);
                _workerConfigure?.Invoke(services);
            });
            return;
        }

        builder.ConfigureServices(services => {
            _clientConfigure?.Invoke(services);
            _workerConfigure?.Invoke(services);
        });
    }

    private protected override WebApplicationFactory<Program> CreateWorker(BrokerPair broker) =>
        new FlowWebAppFactory(
        _mode,
        clientConfigure: null,
        workerConfigure: _workerConfigure,
        rabbitOptions: _rabbitOptions,
        isWorker: true,
        externalBroker: broker);

    internal static void DisableClientWrites(IServiceCollection services) {
        Disable<SchemataProcess>(services);
        Disable<SchemataProcessToken>(services);
        Disable<SchemataProcessTransition>(services);
    }

    private static void Disable<TEntity>(IServiceCollection services) where TEntity : class {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TEntity>, ForbidFlowClientWriteAdvisor<TEntity>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<TEntity>, ForbidFlowClientWriteAdvisor<TEntity>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryRemoveAdvisor<TEntity>, ForbidFlowClientWriteAdvisor<TEntity>>());
    }
}
