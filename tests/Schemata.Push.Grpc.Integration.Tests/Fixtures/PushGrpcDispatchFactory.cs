using System;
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
using Schemata.Push.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Push.Grpc.Integration.Tests.Fixtures;

public enum PushGrpcDispatchMode
{
    Default,
    RabbitMqAfter,
}

internal sealed class ForbidClientWriteAdvisor<TEntity>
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

internal sealed class PushGrpcDispatchFactory : BrokerWebAppFactory<Program>
{
    private readonly PushGrpcDispatchMode              _mode;
    private readonly Action<IServiceCollection>?       _clientConfigure;
    private readonly Action<IServiceCollection>?       _workerConfigure;
    private readonly Action<RabbitMqRequestOptions>?   _rabbitOptions;
    private readonly bool                              _autoForward;
    private readonly bool                              _isWorker;
    private readonly BrokerPair?                       _externalBroker;
    private readonly string                            _environment;





    public PushGrpcDispatchFactory(
        PushGrpcDispatchMode            mode            = PushGrpcDispatchMode.Default,
        Action<IServiceCollection>?     clientConfigure = null,
        Action<IServiceCollection>?     workerConfigure = null,
        Action<RabbitMqRequestOptions>? rabbitOptions   = null,
        bool                            autoForward     = true,
        string                          environment     = "Testing"
    ) : this(mode, clientConfigure, workerConfigure, rabbitOptions, autoForward, isWorker: false, externalBroker: null, environment) { }

    private PushGrpcDispatchFactory(
        PushGrpcDispatchMode            mode,
        Action<IServiceCollection>?     clientConfigure,
        Action<IServiceCollection>?     workerConfigure,
        Action<RabbitMqRequestOptions>? rabbitOptions,
        bool                            autoForward,
        bool                            isWorker,
        BrokerPair?                     externalBroker,
        string                          environment
    ) {
        _mode            = mode;
        _clientConfigure = clientConfigure;
        _workerConfigure = workerConfigure;
        _rabbitOptions   = rabbitOptions;
        _autoForward     = autoForward;
        _isWorker        = isWorker;
        _externalBroker  = externalBroker;
        _environment     = environment;
    }

    public BrokerPair? Broker => OwnedBroker ?? _externalBroker;

    public IServiceProvider ExecutionServices {
        get {
            _ = Server;
            return Worker?.Services ?? Services;
        }
    }

    public bool IsRemote => _mode != PushGrpcDispatchMode.Default;

    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment(_environment);
        builder.UseContentRoot(AppContext.BaseDirectory);

        var dbName = _isWorker ? $"push-grpc-worker-{Guid.NewGuid():n}" : $"push-grpc-client-{Guid.NewGuid():n}";
        var cs     = $"Data Source={dbName};Mode=Memory;Cache=Shared;Default Timeout=30";
        var keepAlive = Own(new SqliteConnection(cs));
        keepAlive.Open();
        builder.UseSetting("SqliteConnectionString", cs);

        if (_mode != PushGrpcDispatchMode.Default && !_isWorker) {
            var broker = OwnedBroker = Own(new BrokerPair($"push-grpc-{Guid.NewGuid():n}", "push-grpc-requests", autoForward: _autoForward));
            builder.UseSetting("Test:DispatchClient", "true");
            builder.ConfigureServices(services => {
                broker.ConfigureClient(services, _rabbitOptions);
                DisableClientBusinessWrites(services);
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
        new PushGrpcDispatchFactory(
        _mode,
        clientConfigure: null,
        workerConfigure: _workerConfigure,
        rabbitOptions: _rabbitOptions,
        autoForward: _autoForward,
        isWorker: true,
        externalBroker: broker,
        environment: _environment);



    private static void DisableClientBusinessWrites(IServiceCollection services) {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataPushSubscription>, ForbidClientWriteAdvisor<SchemataPushSubscription>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<SchemataPushSubscription>, ForbidClientWriteAdvisor<SchemataPushSubscription>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryRemoveAdvisor<SchemataPushSubscription>, ForbidClientWriteAdvisor<SchemataPushSubscription>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJob>, ForbidClientWriteAdvisor<SchemataJob>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<SchemataJob>, ForbidClientWriteAdvisor<SchemataJob>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryRemoveAdvisor<SchemataJob>, ForbidClientWriteAdvisor<SchemataJob>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, ForbidClientWriteAdvisor<SchemataJobExecution>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<SchemataJobExecution>, ForbidClientWriteAdvisor<SchemataJobExecution>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryRemoveAdvisor<SchemataJobExecution>, ForbidClientWriteAdvisor<SchemataJobExecution>>());
    }
}
