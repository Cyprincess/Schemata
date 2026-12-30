using System;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Authorization.Integration.Tests.Fixtures;

public class WebAppFactory : BrokerWebAppFactory<ProtocolTestHost>
{
    private readonly Action<IServiceCollection>? _configure;
    private readonly Action<IServiceCollection>? _workerConfigure;
    private readonly string                      _environment;
    private readonly string?                     _sqlitePath;
    private readonly bool                        _remote;
    private readonly bool                        _isWorker;
    private readonly string?                     _workerEnvironment;
    private readonly string?                     _sharedConnectionString;
    private readonly BrokerPair?                 _externalBroker;

    private SqliteConnection? _keepAlive;



    public const string InteractionScheme = "InteractionTest";

    public WebAppFactory()
        : this("Testing", null, null, null, false, false, null, null) { }

    private WebAppFactory(
        string                      environment,
        Action<IServiceCollection>? configure,
        Action<IServiceCollection>? workerConfigure,
        string?                     sqlitePath,
        bool                        remote,
        bool                        isWorker,
        string?                     sharedConnectionString,
        BrokerPair?                 externalBroker,
        string?                     workerEnvironment = null
    ) {
        _environment            = environment;
        _configure              = configure;
        _workerConfigure        = workerConfigure;
        _sqlitePath             = sqlitePath;
        _remote                 = remote;
        _isWorker               = isWorker;
        _workerEnvironment     = workerEnvironment;
        _sharedConnectionString = sharedConnectionString;
        _externalBroker         = externalBroker;
    }

    internal BrokerPair? Broker => OwnedBroker ?? _externalBroker;

    public WebAppFactory WithEnvironment(string environment) =>
        new(environment, _configure, _workerConfigure, _sqlitePath, _remote, _isWorker, _sharedConnectionString, _externalBroker, _workerEnvironment);

    public WebAppFactory WithWorkerEnvironment(string environment) =>
        new(_environment, _configure, _workerConfigure, _sqlitePath, _remote, _isWorker, _sharedConnectionString, _externalBroker, environment);

    public WebAppFactory WithServices(Action<IServiceCollection> configure) =>
        new(_environment, _configure + configure, _workerConfigure, _sqlitePath, _remote, _isWorker, _sharedConnectionString, _externalBroker, _workerEnvironment);

    public WebAppFactory WithWorkerServices(Action<IServiceCollection> configure) =>
        new(_environment, _configure, _workerConfigure + configure, _sqlitePath, _remote, _isWorker, _sharedConnectionString, _externalBroker, _workerEnvironment);

    public WebAppFactory WithSqliteFile(string path) =>
        new(_environment, _configure, _workerConfigure, path, _remote, _isWorker, _sharedConnectionString, _externalBroker, _workerEnvironment);

    public WebAppFactory WithRabbitMq(bool enabled = true) =>
        new(_environment, _configure, _workerConfigure, _sqlitePath, enabled, false, _sharedConnectionString, _externalBroker, _workerEnvironment);

    public WebAppFactory WithHistoricalFlows() => WithEnvironment("Historical");

    public WebAppFactory WithAuthenticatedInteraction() =>
        WithServices(services => services.AddAuthentication(InteractionScheme)
                                         .AddScheme<AuthenticationSchemeOptions, InteractionHandler>(InteractionScheme, null));

    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment(_environment);
        builder.UseSetting(ProtocolTestHost.HostSetting, "true");
        builder.UseContentRoot(AppContext.BaseDirectory);

        if (_remote && !_isWorker) {
            var connectionString = !string.IsNullOrWhiteSpace(_sqlitePath)
                ? $"Data Source={_sqlitePath};Pooling=False"
                : _sharedConnectionString ?? $"Data Source=authz-rpc-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
            if (string.IsNullOrWhiteSpace(_sqlitePath)) {
                _keepAlive = Own(new SqliteConnection(connectionString));
                _keepAlive.Open();
            }

            var broker = OwnedBroker = Own(new BrokerPair($"authz-{Guid.NewGuid():n}", "authz-requests", autoForward: true));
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
            } else if (!string.IsNullOrWhiteSpace(_sqlitePath)) {
                builder.UseSetting("SqliteConnectionString", $"Data Source={_sqlitePath};Pooling=False");
            }

            builder.UseSetting("Authorization:SkipSeed", "true");
            builder.ConfigureServices(services => {
                _configure?.Invoke(services);
                _workerConfigure?.Invoke(services);
                _externalBroker?.ConfigureWorker(services);
            });
            return;
        }

        if (!string.IsNullOrWhiteSpace(_sqlitePath)) {
            builder.UseSetting("SqliteConnectionString", $"Data Source={_sqlitePath};Pooling=False");
        }

        if (_configure is not null) {
            builder.ConfigureServices(_configure);
        }
    }

    private protected override WebApplicationFactory<ProtocolTestHost> CreateWorker(BrokerPair broker) =>
        new WebAppFactory(
        _workerEnvironment ?? _environment,
        _configure,
        _workerConfigure,
        _sqlitePath,
        remote: false,
        isWorker: true,
        sharedConnectionString: _keepAlive?.ConnectionString,
        externalBroker: broker);



    public sealed class InteractionHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory                               logger,
        UrlEncoder                                   encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (Request.Headers.Authorization != InteractionScheme) {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity([
                new(IdentityClaims.Subject, "users/u-1"),
            ], InteractionScheme));
            return Task.FromResult(AuthenticateResult.Success(new(principal, Scheme.Name)));
        }
    }

}
