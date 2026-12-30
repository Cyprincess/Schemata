using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.Claims;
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
using Schemata.Insight.Skeleton.Advisors;
using Schemata.Insight.Skeleton.Catalog;
using Schemata.Insight.Skeleton.Models;

namespace Schemata.Insight.Http.Integration.Tests.Fixtures;

public enum InsightHttpDispatchMode
{
    Default,
    RabbitMqAfter,
}

internal sealed class ForbidInsightClientReadAdvisor : IInsightSourceAdvisor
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
    private readonly InsightHttpDispatchMode     _mode;
    private readonly Action<IServiceCollection>? _clientConfigure;
    private readonly Action<IServiceCollection>? _workerConfigure;
    private readonly bool                        _isWorker;
    private readonly BrokerPair?                 _externalBroker;





    public WebAppFactory() : this("Testing", InsightHttpDispatchMode.Default, null, null, false, null) { }

    private WebAppFactory(
        string                      environment,
        InsightHttpDispatchMode     mode,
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

    public bool IsRemote => _mode != InsightHttpDispatchMode.Default;

    public WebAppFactory WithAuthentication(bool useDefaultScheme = false) =>
        new(useDefaultScheme ? "DefaultAuthenticated" : "Authenticated", _mode, _clientConfigure, _workerConfigure, _isWorker, _externalBroker);

    internal WebAppFactory WithSourceEntity(bool custom) =>
        new(custom ? "CustomSource" : "Testing", _mode, _clientConfigure, _workerConfigure, _isWorker, _externalBroker);

    internal WebAppFactory WithWireFixtures() =>
        new("CanonicalWire", _mode, _clientConfigure, _workerConfigure, _isWorker, _externalBroker);

    public WebAppFactory WithServices(Action<IServiceCollection> configure) =>
        new(_environment, _mode, _clientConfigure + configure, _workerConfigure + configure, _isWorker, _externalBroker);

    public WebAppFactory WithClientServices(Action<IServiceCollection> configure) =>
        new(_environment, _mode, _clientConfigure + configure, _workerConfigure, _isWorker, _externalBroker);

    public WebAppFactory WithWorkerServices(Action<IServiceCollection> configure) =>
        new(_environment, _mode, _clientConfigure, _workerConfigure + configure, _isWorker, _externalBroker);

    public WebAppFactory WithDispatchMode(InsightHttpDispatchMode mode) =>
        new(_environment, mode, _clientConfigure, _workerConfigure, false, null);

    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment(_environment);
        builder.UseContentRoot(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!);

        var dbName = _isWorker ? $"insight-http-worker-{Guid.NewGuid():n}" : $"insight-http-client-{Guid.NewGuid():n}";
        var cs     = $"Data Source={dbName};Mode=Memory;Cache=Shared";
        var keepAlive = Own(new SqliteConnection(cs));
        keepAlive.Open();
        builder.UseSetting("SqliteConnectionString", cs);

        if (_mode != InsightHttpDispatchMode.Default && !_isWorker) {
            var broker = OwnedBroker = Own(new BrokerPair($"insight-http-{Guid.NewGuid():n}", "insight-http-requests", autoForward: true));
            builder.UseSetting("Test:DispatchClient", "true");
            builder.ConfigureServices(services => {
                broker.ConfigureClient(services);
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IInsightSourceAdvisor, ForbidInsightClientReadAdvisor>());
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


}
