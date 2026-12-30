using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Claims;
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
using Schemata.Insight.Skeleton.Advisors;
using Schemata.Insight.Skeleton.Catalog;
using Schemata.Insight.Skeleton.Models;

namespace Schemata.Insight.Grpc.Integration.Tests.Fixtures;

public enum InsightGrpcDispatchMode
{
    Default,
    RabbitMqAfter,
}

internal sealed class ForbidInsightGrpcClientReadAdvisor : IInsightSourceAdvisor
{
    public int Order => int.MinValue;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext    context,
        SourceBinding    binding,
        SourceConfig     config,
        ClaimsPrincipal? principal,
        CancellationToken ct = default
    ) => throw new InvalidOperationException("Client container must not execute Insight source reads.");
}

public class WebAppFactory : BrokerWebAppFactory<Program>
{
    private readonly string                      _environment;
    private readonly InsightGrpcDispatchMode     _mode;
    private readonly Action<IServiceCollection>? _clientConfigure;
    private readonly Action<IServiceCollection>? _workerConfigure;
    private readonly bool                        _isWorker;
    private readonly BrokerPair?                 _externalBroker;





    public WebAppFactory() : this("Testing", InsightGrpcDispatchMode.Default, null, null, false, null) { }

    private WebAppFactory(
        string                      environment,
        InsightGrpcDispatchMode     mode,
        Action<IServiceCollection>? clientConfigure,
        Action<IServiceCollection>? workerConfigure,
        bool                        isWorker,
        BrokerPair?                 externalBroker
    ) {
        _environment     = environment;
        _mode            = mode;
        _clientConfigure = clientConfigure;
        _workerConfigure = workerConfigure;
        _isWorker        = isWorker;
        _externalBroker  = externalBroker;
    }

    internal BrokerPair? Broker => OwnedBroker ?? _externalBroker;

    public bool IsRemote => _mode != InsightGrpcDispatchMode.Default;

    public WebAppFactory WithAuthentication() =>
        new("Authenticated", _mode, _clientConfigure, _workerConfigure, _isWorker, _externalBroker);

    public WebAppFactory WithServices(Action<IServiceCollection> configure) =>
        new(_environment, _mode, _clientConfigure + configure, _workerConfigure + configure, _isWorker, _externalBroker);

    public WebAppFactory WithDispatchMode(InsightGrpcDispatchMode mode) =>
        new(_environment, mode, _clientConfigure, _workerConfigure, false, null);

    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment(_environment);
        builder.UseContentRoot(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!);

        var dbName = _isWorker ? $"insight-grpc-worker-{Guid.NewGuid():n}" : $"insight-grpc-client-{Guid.NewGuid():n}";
        var cs     = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        var keepAlive = Own(new SqliteConnection(cs));
        keepAlive.Open();
        builder.UseSetting("SqliteConnectionString", cs);

        if (_mode != InsightGrpcDispatchMode.Default && !_isWorker) {
            var broker = OwnedBroker = Own(new BrokerPair($"insight-grpc-{Guid.NewGuid():n}", "insight-grpc-requests", autoForward: true));
            builder.UseSetting("Test:DispatchClient", "true");
            builder.ConfigureServices(services => {
                broker.ConfigureClient(services);
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IInsightSourceAdvisor, ForbidInsightGrpcClientReadAdvisor>());
                _clientConfigure?.Invoke(services);
            });
            return;
        }

        if (_isWorker && _externalBroker is not null) {
            builder.ConfigureServices(services => {
                _externalBroker.ConfigureWorker(services);
                _workerConfigure?.Invoke(services);
            });
            return;
        }

        if (_clientConfigure is not null) {
            builder.ConfigureServices(_clientConfigure);
        }
    }

    private protected override WebApplicationFactory<Program> CreateWorker(BrokerPair broker) =>
        new WebAppFactory(
        _environment,
        _mode,
        clientConfigure: null,
        workerConfigure: _workerConfigure,
        isWorker: true,
        externalBroker: broker);

    public GrpcChannel CreateGrpcChannel() {
        var client = CreateClient(new() { BaseAddress = new("http://localhost") });
        return GrpcChannel.ForAddress(client.BaseAddress!, new() { HttpClient = client });
    }


}
