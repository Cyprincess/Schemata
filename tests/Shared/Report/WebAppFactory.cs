using System;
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

using Schemata.Abstractions.Advisors;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Report.Skeleton.Entities;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Report.Testing;

public enum ReportDispatchMode
{
    Default,
    RabbitMqAfter,
}

internal sealed class ForbidReportClientWriteAdvisor<TEntity>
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

public sealed class WebAppFactory : BrokerWebAppFactory<Program>
{
    private readonly ReportDispatchMode              _mode;
    private readonly Action<IServiceCollection>?     _clientConfigure;
    private readonly Action<IServiceCollection>?     _workerConfigure;
    private readonly Action<RabbitMqRequestOptions>? _rabbitOptions;
    private readonly string                          _environment;
    private readonly bool                            _isWorker;
    private readonly BrokerPair?                     _externalBroker;





    public WebAppFactory() : this("Development", ReportDispatchMode.Default, null, null, null, false, null) { }

    internal WebAppFactory(Action<IServiceCollection> configure)
        : this("Development", ReportDispatchMode.Default, null, configure, null, false, null) { }

    internal WebAppFactory(string environment)
        : this(environment, ReportDispatchMode.Default, null, null, null, false, null) { }

    internal WebAppFactory(
        ReportDispatchMode              mode,
        Action<IServiceCollection>?     clientConfigure = null,
        Action<IServiceCollection>?     workerConfigure = null,
        Action<RabbitMqRequestOptions>? rabbitOptions   = null,
        string                          environment     = "Development"
    ) : this(environment, mode, clientConfigure, workerConfigure, rabbitOptions, false, null) { }

    private WebAppFactory(
        string                          environment,
        ReportDispatchMode              mode,
        Action<IServiceCollection>?     clientConfigure,
        Action<IServiceCollection>?     workerConfigure,
        Action<RabbitMqRequestOptions>? rabbitOptions,
        bool                            isWorker,
        BrokerPair?                     externalBroker
    ) {
        _environment     = environment;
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

    public bool IsRemote => _mode != ReportDispatchMode.Default;

    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment(_environment);
        builder.UseContentRoot(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!);

        var dbName = _isWorker ? $"report-worker-{Guid.NewGuid():n}" : $"report-client-{Guid.NewGuid():n}";
        var cs     = $"Data Source={dbName};Mode=Memory;Cache=Shared;Default Timeout=30";
        var keepAlive = Own(new SqliteConnection(cs));
        keepAlive.Open();
        builder.UseSetting("ReportConnectionString", cs);

        if (_mode != ReportDispatchMode.Default && !_isWorker) {
            var broker = OwnedBroker = Own(new BrokerPair($"report-{Guid.NewGuid():n}", "report-requests", autoForward: true));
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
        new WebAppFactory(
        _environment,
        _mode,
        clientConfigure: null,
        workerConfigure: _workerConfigure,
        rabbitOptions: _rabbitOptions,
        isWorker: true,
        externalBroker: broker);

    public GrpcChannel CreateGrpcChannel() {
        var client = CreateClient(new() { BaseAddress = new("http://localhost") });
        return GrpcChannel.ForAddress(client.BaseAddress!, new() { HttpClient = client });
    }



    private static void DisableClientWrites(IServiceCollection services) {
        Disable<SchemataReport>(services);
        Disable<SchemataReportSnapshot>(services);
        Disable<SchemataReportSnapshotChunk>(services);
        Disable<SchemataJob>(services);
        Disable<SchemataJobExecution>(services);
    }

    private static void Disable<TEntity>(IServiceCollection services) where TEntity : class {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TEntity>, ForbidReportClientWriteAdvisor<TEntity>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<TEntity>, ForbidReportClientWriteAdvisor<TEntity>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryRemoveAdvisor<TEntity>, ForbidReportClientWriteAdvisor<TEntity>>());
    }
}
