using System;
using System.Collections.Generic;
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
using Schemata.Quota.Skeleton.Entities;

namespace Schemata.Quota.Http.Integration.Tests.Fixtures;

public enum QuotaHttpDispatchMode
{
    Default,
    RabbitMqAfter,
}

internal sealed class ForbidQuotaClientWriteAdvisor<TEntity>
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

internal sealed class QuotaDispatchFactory : BrokerWebAppFactory<Program>
{
    private readonly QuotaHttpDispatchMode           _mode;
    private readonly Action<IServiceCollection>?     _clientConfigure;
    private readonly Action<IServiceCollection>?     _workerConfigure;
    private readonly Action<RabbitMqRequestOptions>? _rabbitOptions;
    private readonly string                          _environment;
    private readonly bool                            _isWorker;
    private readonly BrokerPair?                     _externalBroker;





    public QuotaDispatchFactory(
        QuotaHttpDispatchMode           mode            = QuotaHttpDispatchMode.Default,
        Action<IServiceCollection>?     clientConfigure = null,
        Action<IServiceCollection>?     workerConfigure = null,
        Action<RabbitMqRequestOptions>? rabbitOptions   = null,
        string                          environment     = "Testing"
    ) : this(mode, clientConfigure, workerConfigure, rabbitOptions, environment, false, null) { }

    private QuotaDispatchFactory(
        QuotaHttpDispatchMode           mode,
        Action<IServiceCollection>?     clientConfigure,
        Action<IServiceCollection>?     workerConfigure,
        Action<RabbitMqRequestOptions>? rabbitOptions,
        string                          environment,
        bool                            isWorker,
        BrokerPair?                     externalBroker
    ) {
        _mode            = mode;
        _clientConfigure = clientConfigure;
        _workerConfigure = workerConfigure;
        _rabbitOptions   = rabbitOptions;
        _environment     = environment;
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

    public bool IsRemote => _mode != QuotaHttpDispatchMode.Default;

    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment(_environment);
        builder.UseContentRoot(AppContext.BaseDirectory);

        var dbName = _isWorker ? $"quota-http-worker-{Guid.NewGuid():n}" : $"quota-http-client-{Guid.NewGuid():n}";
        var cs     = $"Data Source={dbName};Mode=Memory;Cache=Shared;Default Timeout=30";
        var keepAlive = Own(new SqliteConnection(cs));
        keepAlive.Open();
        builder.UseSetting("SqliteConnectionString", cs);

        if (_mode != QuotaHttpDispatchMode.Default && !_isWorker) {
            var broker = OwnedBroker = Own(new BrokerPair($"quota-http-{Guid.NewGuid():n}", "quota-http-requests", autoForward: true));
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
        new QuotaDispatchFactory(
        _mode,
        clientConfigure: null,
        workerConfigure: _workerConfigure,
        rabbitOptions: _rabbitOptions,
        environment: _environment,
        isWorker: true,
        externalBroker: broker);



    private static void DisableClientWrites(IServiceCollection services) {
        Disable<SchemataQuotaAccount>(services);
        Disable<SchemataQuotaSegment>(services);
        Disable<SchemataQuotaReservation>(services);
        Disable<SchemataQuotaReservationItem>(services);
        Disable<SchemataQuotaLedgerEntry>(services);
    }

    private static void Disable<TEntity>(IServiceCollection services) where TEntity : class {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TEntity>, ForbidQuotaClientWriteAdvisor<TEntity>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<TEntity>, ForbidQuotaClientWriteAdvisor<TEntity>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryRemoveAdvisor<TEntity>, ForbidQuotaClientWriteAdvisor<TEntity>>());
    }
}
