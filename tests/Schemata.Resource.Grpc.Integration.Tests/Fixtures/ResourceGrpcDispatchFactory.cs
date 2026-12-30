using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using ProtoBuf.Grpc.Configuration;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Resource.Grpc.Integration.Tests.Fixtures;

public enum ResourceGrpcDispatchMode
{
    Default,
    RabbitMqAfter,
}

internal sealed class ForbidGrpcClientWriteAdvisor<TEntity>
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

internal sealed class ResourceGrpcDispatchFactory : BrokerWebAppFactory<Program>
{
    private readonly ResourceGrpcDispatchMode              _mode;
    private readonly Action<IServiceCollection>?           _clientConfigure;
    private readonly Action<IServiceCollection>?           _workerConfigure;
    private readonly Action<RabbitMqRequestOptions>?       _rabbitOptions;
    private readonly IReadOnlyDictionary<string, string?>? _settings;
    private readonly bool                                  _autoForward;
    private readonly bool                                  _isWorker;
    private readonly BrokerPair?                           _externalBroker;





    public ResourceGrpcDispatchFactory(
        ResourceGrpcDispatchMode              mode            = ResourceGrpcDispatchMode.Default,
        Action<IServiceCollection>?           clientConfigure = null,
        Action<IServiceCollection>?           workerConfigure = null,
        Action<RabbitMqRequestOptions>?       rabbitOptions   = null,
        IReadOnlyDictionary<string, string?>? settings        = null,
        bool                                  autoForward     = true
    ) : this(mode, clientConfigure, workerConfigure, rabbitOptions, settings, autoForward, isWorker: false, externalBroker: null) { }

    private ResourceGrpcDispatchFactory(
        ResourceGrpcDispatchMode              mode,
        Action<IServiceCollection>?           clientConfigure,
        Action<IServiceCollection>?           workerConfigure,
        Action<RabbitMqRequestOptions>?       rabbitOptions,
        IReadOnlyDictionary<string, string?>? settings,
        bool                                  autoForward,
        bool                                  isWorker,
        BrokerPair?                           externalBroker
    ) {
        _mode            = mode;
        _clientConfigure = clientConfigure;
        _workerConfigure = workerConfigure;
        _rabbitOptions   = rabbitOptions;
        _settings        = settings;
        _autoForward     = autoForward;
        _isWorker        = isWorker;
        _externalBroker  = externalBroker;
    }

    public BrokerPair? Broker => OwnedBroker ?? _externalBroker;

    public IServiceProvider ExecutionServices {
        get {
            _ = Server;
            return Worker?.Services ?? Services;
        }
    }

    public bool IsRemote => _mode != ResourceGrpcDispatchMode.Default;

    public GrpcChannel CreateGrpcChannel() {
        var client = CreateClient(new() { BaseAddress = new("http://localhost") });
        return GrpcChannel.ForAddress(client.BaseAddress!, new() { HttpClient = client });
    }

    public (GrpcChannel Channel, ClientFactory Client) CreateGrpcChannelWithClient() =>
        (CreateGrpcChannel(), ResourceTestClients.Create(Services));

    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment("Testing");
        builder.UseContentRoot(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!);

        if (_settings is not null) {
            foreach (var (key, value) in _settings) {
                builder.UseSetting(key, value);
            }
        }

        var dbName = _isWorker ? $"resource-grpc-worker-{Guid.NewGuid():n}" : $"resource-grpc-client-{Guid.NewGuid():n}";
        var cs     = $"Data Source={dbName};Mode=Memory;Cache=Shared;Default Timeout=30";
        var keepAlive = Own(new SqliteConnection(cs));
        keepAlive.Open();
        builder.UseSetting("SqliteConnectionString", cs);

        if (_mode != ResourceGrpcDispatchMode.Default && !_isWorker) {
            var broker = OwnedBroker = Own(new BrokerPair($"resource-grpc-{Guid.NewGuid():n}", "resource-grpc-requests", autoForward: _autoForward));
            builder.UseSetting("Test:DispatchClient", "true");
            builder.ConfigureServices(services => {
                DisableHostedServices(services, typeof(Schemata.Scheduling.Foundation.SchedulingInitializer<,>).Assembly);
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
        new ResourceGrpcDispatchFactory(
        _mode,
        clientConfigure: null,
        workerConfigure: _workerConfigure,
        rabbitOptions: _rabbitOptions,
        settings: _settings,
        autoForward: _autoForward,
        isWorker: true,
        externalBroker: broker);



    private static void DisableClientWrites(IServiceCollection services) {
        Disable<IdempotentOrder>(services);
        Disable<Student>(services);
        Disable<Trash>(services);
        Disable<LockedStudent>(services);
        Disable<SchemataJob>(services);
        Disable<SchemataJobExecution>(services);
    }

    private static void Disable<TEntity>(IServiceCollection services) where TEntity : class {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TEntity>, ForbidGrpcClientWriteAdvisor<TEntity>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<TEntity>, ForbidGrpcClientWriteAdvisor<TEntity>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryRemoveAdvisor<TEntity>, ForbidGrpcClientWriteAdvisor<TEntity>>());
    }
}
