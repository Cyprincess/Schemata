using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;

namespace Schemata.Identity.Foundation.Integration.Tests.Fixtures;

public sealed class WebAppFactory : BrokerWebAppFactory<Program>
{
    private readonly Action<IServiceCollection>?          _configure;
    private readonly Action<IServiceCollection>?          _workerConfigure;
    private readonly string                               _environment;
    private readonly Dictionary<string, string?>          _settings;
    private readonly bool                                 _remote;
    private readonly bool                                 _isWorker;
    private readonly string?                              _sharedConnectionString;
    private readonly BrokerPair?                          _externalBroker;

    private SqliteConnection? _keepAlive;



    public WebAppFactory()
        : this("Testing", null, null, new(StringComparer.OrdinalIgnoreCase), false, false, null, null) { }

    private WebAppFactory(
        string                                environment,
        Action<IServiceCollection>?           configure,
        Action<IServiceCollection>?           workerConfigure,
        Dictionary<string, string?>           settings,
        bool                                  remote,
        bool                                  isWorker,
        string?                               sharedConnectionString,
        BrokerPair?                           externalBroker
    ) {
        _environment            = environment;
        _configure              = configure;
        _workerConfigure        = workerConfigure;
        _settings               = new(settings, StringComparer.OrdinalIgnoreCase);
        _remote                 = remote;
        _isWorker               = isWorker;
        _sharedConnectionString = sharedConnectionString;
        _externalBroker         = externalBroker;
    }

    internal BrokerPair? Broker => OwnedBroker ?? _externalBroker;

    public WebAppFactory WithAuthentication() =>
        new("Authenticated", _configure, _workerConfigure, _settings, _remote, _isWorker, _sharedConnectionString, _externalBroker);

    public WebAppFactory WithTenancy() =>
        new("Tenanted", _configure, _workerConfigure, _settings, _remote, _isWorker, _sharedConnectionString, _externalBroker);

    public WebAppFactory WithServices(Action<IServiceCollection> configure) =>
        new(_environment, _configure + configure, _workerConfigure, _settings, _remote, _isWorker, _sharedConnectionString, _externalBroker);

    public WebAppFactory WithWorkerServices(Action<IServiceCollection> configure) =>
        new(_environment, _configure, _workerConfigure + configure, _settings, _remote, _isWorker, _sharedConnectionString, _externalBroker);

    public WebAppFactory WithSetting(string key, string? value) {
        var next = new Dictionary<string, string?>(_settings, StringComparer.OrdinalIgnoreCase) { [key] = value };
        return new(_environment, _configure, _workerConfigure, next, _remote, _isWorker, _sharedConnectionString, _externalBroker);
    }

    public WebAppFactory WithRabbitMq(bool enabled = true) =>
        new(_environment, _configure, _workerConfigure, _settings, enabled, false, _sharedConnectionString, _externalBroker);

    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment(_environment);
        builder.UseContentRoot(Path.GetDirectoryName(typeof(WebAppFactory).Assembly.Location)!);

        foreach (var (key, value) in _settings) {
            builder.UseSetting(key, value);
        }

        if (_remote && !_isWorker) {
            var connectionString = _sharedConnectionString
                                ?? $"Data Source=identity-rpc-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
            _keepAlive = Own(new SqliteConnection(connectionString));
            _keepAlive.Open();
            var broker = OwnedBroker = Own(new BrokerPair($"identity-{Guid.NewGuid():n}", "identity-requests", autoForward: true));

            builder.UseSetting("SqliteConnectionString", connectionString);
            builder.ConfigureServices(services => {
                _configure?.Invoke(services);
                broker.ConfigureClient(services);
            });
            return;
        }

        if (_isWorker) {
            if (!string.IsNullOrWhiteSpace(_sharedConnectionString)) {
                builder.UseSetting("SqliteConnectionString", _sharedConnectionString);
            }

            builder.UseSetting("Identity:SkipSeed", "true");
            builder.ConfigureServices(services => {
                _configure?.Invoke(services);
                _workerConfigure?.Invoke(services);
                _externalBroker?.ConfigureWorker(services);
            });
            return;
        }

        if (_configure is not null) {
            builder.ConfigureServices(_configure);
        }
    }

    private protected override WebApplicationFactory<Program> CreateWorker(BrokerPair broker) =>
        new WebAppFactory(
        _environment,
        _configure,
        _workerConfigure,
        _settings,
        remote: false,
        isWorker: true,
        sharedConnectionString: _keepAlive?.ConnectionString,
        externalBroker: broker);


}
