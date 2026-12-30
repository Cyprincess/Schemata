using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Schemata.Abstractions.Advisors;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Tests.SchedulingTransport;

public enum SchedulingDispatchMode
{
    Default,
    RabbitMqAfter,
}

internal sealed class ForbidSchedulingClientWriteAdvisor<TEntity>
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

internal sealed class SchedulingDispatchFactory : BrokerWebAppFactory<Program>
{
    private readonly SchedulingDispatchMode _mode;
    private readonly bool _mapBothTransports;
    private readonly bool _useSecurity;
    private readonly BrokerPair? _workerBroker;

    public SchedulingDispatchFactory(SchedulingDispatchMode mode = SchedulingDispatchMode.Default,
        bool mapBothTransports = false, bool useSecurity = true)
        : this(mode, mapBothTransports, useSecurity, null) { }

    private SchedulingDispatchFactory(SchedulingDispatchMode mode, bool mapBothTransports, bool useSecurity, BrokerPair? workerBroker) {
        _mode = mode;
        _mapBothTransports = mapBothTransports;
        _useSecurity = useSecurity;
        _workerBroker = workerBroker;
    }

    public BrokerPair? Broker => OwnedBroker;

    public IServiceProvider ExecutionServices {
        get {
            _ = Server;
            return Worker?.Services ?? Services;
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment("Testing");
        builder.UseContentRoot(Path.GetDirectoryName(typeof(Program).Assembly.Location)!);
        if (_useSecurity) builder.UseSetting("SchedulingSecurity", "true");
        if (_mapBothTransports) builder.UseSetting("MapBothTransports", "true");

        var dbName = $"sched-security-{Guid.NewGuid():n}";
        var cs     = $"Data Source={dbName};Mode=Memory;Cache=Shared;Default Timeout=30";
        var keepAlive = Own(new SqliteConnection(cs));
        keepAlive.Open();
        builder.UseSetting("SqliteConnectionString", cs);

        if (_workerBroker is not null) {
            builder.ConfigureServices(services => _workerBroker.ConfigureWorker(services));
        } else if (_mode == SchedulingDispatchMode.RabbitMqAfter) {
            var broker = OwnedBroker = Own(new BrokerPair($"sched-{Guid.NewGuid():n}", "sched-requests", autoForward: true));
            builder.UseSetting("Test:DispatchClient", "true");
            builder.ConfigureServices(services => {
                DisableHostedServices(services, typeof(Schemata.Scheduling.Foundation.SchedulingInitializer<,>).Assembly);
                broker.ConfigureClient(services);
                DisableClientWrites(services);
            });
        }
    }

    private protected override WebApplicationFactory<Program> CreateWorker(BrokerPair broker) =>
        new SchedulingDispatchFactory(_mode, _mapBothTransports, _useSecurity, broker);

    private static void DisableClientWrites(IServiceCollection services) {
        Disable<SchemataJob>(services);
        Disable<SchemataJobExecution>(services);
    }

    private static void Disable<TEntity>(IServiceCollection services) where TEntity : class {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TEntity>, ForbidSchedulingClientWriteAdvisor<TEntity>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<TEntity>, ForbidSchedulingClientWriteAdvisor<TEntity>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryRemoveAdvisor<TEntity>, ForbidSchedulingClientWriteAdvisor<TEntity>>());
    }
}
