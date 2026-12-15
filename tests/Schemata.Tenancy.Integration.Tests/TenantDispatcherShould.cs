using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using RabbitMQ.Client;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Messaging.RabbitMq;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Advisors;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Schemata.Transport.RabbitMq;
using Xunit;

using Schemata.Abstractions.Advisors;
namespace Schemata.Tenancy.Integration.Tests;

/// <summary>
///     Verifies that a tenant scope binds the public dispatcher interfaces and the concrete
///     <see cref="InProcessRequestDispatcher" /> to the same owner: in-process hosts get a
///     tenant-bound dispatcher whose handlers and advisors resolve tenant-side, while a host whose
///     dispatcher slots belong to a broker transport keeps publishing outbound through that
///     transport and uses the in-process dispatcher only for inbound consumption.
/// </summary>
[Trait("Layer", "Integration")]
public class TenantDispatcherShould
{
    [Fact]
    public async Task Bind_Public_Interfaces_To_The_Tenant_Dispatcher_When_The_Host_Dispatches_In_Process() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var handled = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(handled);
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        services.AddInProcessRequestDispatcher();
        services.AddSingleton<IRequestHandler<HostProbe, string>>(new HostProbeHandler(handled));
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, tenant, _) => tenant.AddScoped<IRequestHandler<TenantProbe, string>, TenantProbeHandler>()));
        await using var root = services.BuildServiceProvider();
        var (tenantA, tenantB) = await CreateTenantsAsync(root, "tenant-a", "tenant-b");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scopeA = await factory.CreateAsync(new(tenantA.Uid));
        var requestDispatcher = scopeA.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.Same(requestDispatcher, scopeA.ServiceProvider.GetRequiredService<ICommandDispatcher>());
        Assert.Same(requestDispatcher, scopeA.ServiceProvider.GetRequiredService<IQueryDispatcher>());
        Assert.Same(requestDispatcher, scopeA.ServiceProvider.GetRequiredService<InProcessRequestDispatcher>());

        var resultA = await requestDispatcher.SendAsync<TenantProbe, string>(new());
        Assert.Equal("tenant-a", resultA);

        Assert.NotNull(tenantB);

        await using var scopeB = await factory.CreateAsync(new(tenantB.Uid));
        var resultB = await scopeB.ServiceProvider.GetRequiredService<IRequestDispatcher>().SendAsync<TenantProbe, string>(new());
        Assert.Equal("tenant-b", resultB);

        // Host-registered handlers stay visible to tenant callers through the composite scope.
        var hostViaTenant = await requestDispatcher.SendAsync<HostProbe, string>(new());
        Assert.Equal("host", hostViaTenant);

        await using var hostScope = root.CreateAsyncScope();
        var hostResult = await hostScope.ServiceProvider.GetRequiredService<IRequestDispatcher>().SendAsync<HostProbe, string>(new());
        Assert.Equal("host", hostResult);

        // The host dispatcher never sees tenant-registered handlers.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => hostScope.ServiceProvider.GetRequiredService<IRequestDispatcher>().SendAsync<TenantProbe, string>(new()));

        Assert.Equal(["tenant-a", "tenant-b", "host", "host"], handled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Capture_From_Opaque_Tenant_Child_Uses_The_Sender_Or_The_Bound_Transition(bool transition) {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, tenant, _) => {
            tenant.AddScoped<IMessageContextPropagator, SenderPropagator>();
            if (transition) {
                tenant.AddScoped<IMessageExecutionScopeRunner>(sp =>
                    new MessageExecutionScopeRunner(new SenderTransitionFactory(sp.GetRequiredService<IServiceScopeFactory>())));
            }
        }));
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var sender = scope.ServiceProvider.GetServices<IMessageContextPropagator>().OfType<SenderPropagator>().Single();
        sender.Value = "sender-initialized";

        var captured = await MessageContexts.CaptureAsync(new OpaqueSender(scope.ServiceProvider));

        Assert.Equal(transition ? "target:sender-initialized" : "sender-initialized", captured.Items[SenderPropagator.Key]);
        Assert.Equal(tenantA.Uid.ToString("D"), captured.Items[TenancyConstants.Messaging.TenantIdKey]);
    }

    [Fact]
    public async Task Capture_From_Tenant_Root_Isolates_And_Disposes_Scoped_Host_Propagators() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var disposed = new List<string>();
        var services = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        services.AddScoped<IMessageContextPropagator>(_ => new ScopedHostCapturePropagator(disposed));
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceProviderFactory<SchemataTenant>>();
        await using var lease = await factory.CreateServiceProviderAsync(tenantA.Uid);

        var first = await MessageContexts.CaptureAsync(new OpaqueRoot(lease.Provider));

        Assert.Equal(tenantA.Uid.ToString("D"), first.Items[TenancyConstants.Messaging.TenantIdKey]);
        Assert.Equal("restored:initial", first.Items[ScopedHostCapturePropagator.Key]);
        Assert.Equal(["restored:initial"], disposed);

        var second = await MessageContexts.CaptureAsync(lease.Provider);

        Assert.Equal(tenantA.Uid.ToString("D"), second.Items[TenancyConstants.Messaging.TenantIdKey]);
        Assert.Equal("restored:initial", second.Items[ScopedHostCapturePropagator.Key]);
        Assert.Equal(["restored:initial", "restored:initial"], disposed);
    }

    [Fact]
    public async Task Keep_Broker_Owned_Public_Interfaces_When_RabbitMQ_Owns_The_Host_Slots() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        string?                      observedExchange   = null;
        string?                      observedRoutingKey = null;
        IDictionary<string, object?>? observedHeaders   = null;

        var channel = new Mock<IChannel>();
        channel.SetupGet(c => c.IsOpen).Returns(true);
        channel.Setup(c => c.QueueDeclareAsync(
                       It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                       It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(),
                       It.IsAny<CancellationToken>()))
               .ReturnsAsync(new QueueDeclareOk("reply", 0, 0));
        channel.Setup(c => c.BasicConsumeAsync(
                       It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
                       It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(),
                       It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync("consumer-tag");
        channel.Setup(c => c.ExchangeDeclareAsync(
                       It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                       It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(),
                       It.IsAny<CancellationToken>()))
               .Returns(Task.CompletedTask);
        channel.Setup(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
               .Returns(Task.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);

        var services = new ServiceCollection();
        var handled = new List<string>();
        services.AddSingleton(handled);
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);
        services.AddSingleton(connections.Object);
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(options => options.Register<TenantProbe, string>("tenant-probe"));
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, tenant, _) => tenant.AddScoped<IRequestHandler<TenantProbe, string>, TenantProbeHandler>()));
        await using var root = services.BuildServiceProvider();

        channel.Setup(c => c.BasicPublishAsync<BasicProperties>(
                       It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                       It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
               .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                   (exchange, routingKey, _, properties, _, _) => {
                       observedExchange   = exchange;
                       observedRoutingKey = routingKey;
                       observedHeaders    = properties.Headers;
                       var correlationId = properties.CorrelationId
                        ?? throw new InvalidOperationException("The dispatcher must publish a correlation id.");
                       root.GetRequiredService<CorrelationTracker>().Complete(correlationId, "broker");
                   })
               .Returns(ValueTask.CompletedTask);

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        // No live broker: the channel mock is the transport boundary, and the reply is completed
        // through the same CorrelationTracker the dispatcher awaits.
        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.IsNotType<InProcessRequestDispatcher>(dispatcher);

        var reply = await dispatcher.SendAsync<TenantProbe, string>(new());

        Assert.Equal("broker", reply);
        Assert.Equal("schemata.requests", observedExchange);
        Assert.Equal("tenant-probe", observedRoutingKey);
        Assert.Empty(handled);

        // The receiver side still resolves the tenant-bound in-process concrete.
        Assert.IsType<InProcessRequestDispatcher>(scope.ServiceProvider.GetRequiredService<InProcessRequestDispatcher>());

        // Outbound RabbitMQ publish must carry the tenant identifier in the actual wire headers.
        Assert.NotNull(observedHeaders);
        var restored = MessageContextHeaders.Read(observedHeaders);
        Assert.Equal(tenantA.Uid.ToString("D"), restored[TenancyConstants.Messaging.TenantIdKey]);
    }

    [Fact]
    public async Task Execute_Tenant_Handlers_And_Advisors_When_InProcess_Precedes_RabbitMQ() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        var channel = new Mock<IChannel>(MockBehavior.Strict);
        var connection = new Mock<IConnection>();
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);
        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);

        var trace    = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(trace);
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        services.AddSingleton(connections.Object);
        services.AddInProcessRequestDispatcher();
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(options => options.Register<TenantCommand, string>("tenant-command"));
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, tenant, _) => {
            tenant.AddScoped<IRequestPipelineAdvisor<TenantCommand, string>, TenantCommandAdvisor>();
            tenant.AddScoped<IRequestHandler<TenantCommand, string>, TenantCommandHandler>();
        }));
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.Same(scope.ServiceProvider.GetRequiredService<InProcessRequestDispatcher>(), dispatcher);

        var result = await dispatcher.SendAsync<TenantCommand, string>(new());
        Assert.Equal("advised:tenant-a", result);
        Assert.Equal(["advisor:tenant-a", "handler:tenant-a"], trace);
        channel.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Keep_Paired_Host_Scope_When_External_Dispatcher_Owns_The_Slots() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        var dispatcherDisposals = 0;
        var services = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        services.AddScoped<ScopedHostCollaborator>();
        services.AddScoped<IRequestDispatcher>(sp => new CollaboratorDispatcher(
            sp.GetRequiredService<ScopedHostCollaborator>(),
            () => dispatcherDisposals++));
        services.AddInProcessRequestDispatcher();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        ScopedHostCollaborator collaboratorFromScope;
        await using (var scope = await factory.CreateAsync(new(tenantA.Uid))) {
            collaboratorFromScope = scope.ServiceProvider.GetRequiredService<ScopedHostCollaborator>();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            Assert.IsNotType<InProcessRequestDispatcher>(dispatcher);
            Assert.Equal("collaborator", await dispatcher.SendAsync<HostProbe, string>(new()));
            Assert.Same(collaboratorFromScope, CollaboratorDispatcher.LastObservedCollaborator);
            Assert.False(collaboratorFromScope.Disposed);
            Assert.Equal(0, dispatcherDisposals);
        }

        Assert.True(collaboratorFromScope.Disposed);
        Assert.Equal(1, collaboratorFromScope.DisposeCount);
        Assert.Equal(1, dispatcherDisposals);
    }

    [Fact]
    public async Task Not_Resolve_A_Host_Dispatcher_While_Building_A_Tenant_Container() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        var resolutions = 0;
        var dispatcher  = new ProbeDispatcher("probe");
        var services    = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        services.AddScoped<IRequestDispatcher>(_ => {
            resolutions++;
            return dispatcher;
        });
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        await using var root = services.BuildServiceProvider();
        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        Assert.Equal(0, resolutions);

        var resolved = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.Equal(1, resolutions);
        Assert.Equal("probe", await resolved.SendAsync<HostProbe, string>(new()));
    }

    [Fact]
    public async Task Keep_The_Host_Dispatcher_When_Another_Registration_Owns_The_Slots() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        var dispatcher = new ProbeDispatcher("probe");
        var services   = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        services.AddScoped<IRequestDispatcher>(_ => dispatcher);
        services.AddInProcessRequestDispatcher();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var resolved = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.IsNotType<InProcessRequestDispatcher>(resolved);
        Assert.Equal("probe", await resolved.SendAsync<HostProbe, string>(new()));
        Assert.IsType<InProcessRequestDispatcher>(scope.ServiceProvider.GetRequiredService<InProcessRequestDispatcher>());
    }

    [Fact]
    public async Task Honor_Host_Override_Registered_After_RabbitMQ() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        var custom      = new ProbeDispatcher("custom");
        var connections = new Mock<IRabbitMqConnectionProvider>();
        var services    = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        services.AddSingleton(connections.Object);
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(options => options.Register<TenantProbe, string>("tenant-probe"));
        services.AddScoped<IRequestDispatcher>(_ => custom);
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var resolved = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.IsNotType<InProcessRequestDispatcher>(resolved);
        Assert.Equal("custom", await resolved.SendAsync<HostProbe, string>(new()));
        Assert.IsNotType<InProcessRequestDispatcher>(scope.ServiceProvider.GetRequiredService<ICommandDispatcher>());
        Assert.IsType<InProcessRequestDispatcher>(scope.ServiceProvider.GetRequiredService<InProcessRequestDispatcher>());
    }

    [Fact]
    public async Task Bind_Tenant_Dispatcher_When_Only_A_Keyed_Dispatcher_Exists_On_Host() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        services.AddKeyedScoped<IRequestDispatcher>("custom", (_, _) => new ProbeDispatcher());
        services.AddInProcessRequestDispatcher();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.Same(scope.ServiceProvider.GetRequiredService<InProcessRequestDispatcher>(), dispatcher);
    }

    [Fact]
    public async Task Leave_Absent_Command_And_Query_Slots_Unregistered_When_Host_Registers_Only_IRequestDispatcher() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        services.AddScoped<InProcessRequestDispatcher>();
        services.AddScoped<IRequestDispatcher>(sp => sp.GetRequiredService<InProcessRequestDispatcher>());
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var isService = scope.ServiceProvider.GetRequiredService<IServiceProviderIsService>();
        Assert.True(isService.IsService(typeof(IRequestDispatcher)));
        Assert.False(isService.IsService(typeof(ICommandDispatcher)));
        Assert.False(isService.IsService(typeof(IQueryDispatcher)));
        Assert.Same(scope.ServiceProvider.GetRequiredService<InProcessRequestDispatcher>(), scope.ServiceProvider.GetService<IRequestDispatcher>());
        Assert.Null(scope.ServiceProvider.GetService<ICommandDispatcher>());
        Assert.Null(scope.ServiceProvider.GetService<IQueryDispatcher>());
    }

    [Fact]
    public async Task Preserve_Transient_Lifetime_For_Custom_Host_Dispatcher() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        services.AddTransient<IRequestDispatcher>(_ => new ProbeDispatcher("transient"));
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var first  = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var second = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.NotSame(first, second);
    }

    [Fact]
    public async Task Enumerate_Custom_Host_Dispatcher_Once_While_Rebinding_InProcess_Dispatcher() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        services.AddInProcessRequestDispatcher();
        services.AddScoped<IRequestDispatcher>(_ => new ProbeDispatcher("custom"));
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var dispatchers = scope.ServiceProvider.GetServices<IRequestDispatcher>().ToList();
        Assert.Equal(2, dispatchers.Count);
        Assert.Same(scope.ServiceProvider.GetRequiredService<InProcessRequestDispatcher>(), Assert.Single(dispatchers.OfType<InProcessRequestDispatcher>()));
        Assert.Single(dispatchers.OfType<ProbeDispatcher>());
    }

    [Fact]
    public async Task Share_One_Scoped_RabbitMq_Dispatcher_Across_Interfaces_And_Publish_Tenant_Headers() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        IDictionary<string, object?>? observedHeaders = null;

        var channel = new Mock<IChannel>();
        channel.SetupGet(c => c.IsOpen).Returns(true);
        channel.Setup(c => c.QueueDeclareAsync(
                       It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                       It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(),
                       It.IsAny<CancellationToken>()))
               .ReturnsAsync(new QueueDeclareOk("reply", 0, 0));
        channel.Setup(c => c.BasicConsumeAsync(
                       It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
                       It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(),
                       It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync("consumer-tag");
        channel.Setup(c => c.ExchangeDeclareAsync(
                       It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                       It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(),
                       It.IsAny<CancellationToken>()))
               .Returns(Task.CompletedTask);
        channel.Setup(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
               .Returns(Task.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);

        var services = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);
        services.AddSingleton(connections.Object);
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(options => options.Register<TenantProbe, string>("tenant-probe"));
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseMessaging();
        await using var root = services.BuildServiceProvider();

        channel.Setup(c => c.BasicPublishAsync<BasicProperties>(
                       It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                       It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
               .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                   (_, _, _, properties, _, _) => {
                       observedHeaders = properties.Headers;
                       var correlationId = properties.CorrelationId
                        ?? throw new InvalidOperationException("The dispatcher must publish a correlation id.");
                       root.GetRequiredService<CorrelationTracker>().Complete(correlationId, "broker");
                   })
               .Returns(ValueTask.CompletedTask);

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var requestDispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var commandDispatcher = scope.ServiceProvider.GetRequiredService<ICommandDispatcher>();
        var queryDispatcher   = scope.ServiceProvider.GetRequiredService<IQueryDispatcher>();
        Assert.Same(requestDispatcher, commandDispatcher);
        Assert.Same(requestDispatcher, queryDispatcher);

        var reply = await commandDispatcher.SendAsync<TenantProbe, string>(new());
        Assert.Equal("broker", reply);
        Assert.NotNull(observedHeaders);
        var restored = MessageContextHeaders.Read(observedHeaders);
        Assert.Equal(tenantA.Uid.ToString("D"), restored[TenancyConstants.Messaging.TenantIdKey]);
    }

    private static async Task<(SchemataTenant A, SchemataTenant? B)> CreateTenantsAsync(
        IServiceProvider root,
        string           first,
        string?          second = null
    ) {
        var tenantA = new SchemataTenant { Name = first };
        var tenantB = second is null ? null : new SchemataTenant { Name = second };
        await using var setup = root.CreateAsyncScope();
        await setup.ServiceProvider.GetRequiredService<TenantStorageShould.Database>().Database.EnsureCreatedAsync();
        var manager = setup.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
        await manager.CreateAsync(tenantA, default);
        if (tenantB is not null) {
            await manager.CreateAsync(tenantB, default);
        }

        return (tenantA, tenantB);
    }

    private class OpaqueSender(IServiceProvider inner) : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IServiceProvider) ? this : inner.GetService(serviceType);
    }

    private sealed class OpaqueRoot(IServiceProvider inner) : OpaqueSender(inner), IServiceScope
    {
        public IServiceProvider ServiceProvider => this;
        public void Dispose() { }
    }

    private sealed class SenderTransitionFactory(IServiceScopeFactory scopes) : IMessageExecutionScopeFactory
    {
        public ValueTask<MessageExecutionScope> CreateAsync(MessageContext? context, CancellationToken ct = default) {
            var scope = scopes.CreateAsyncScope();
            scope.ServiceProvider.GetServices<IMessageContextPropagator>().OfType<SenderPropagator>().Single().IsTarget = true;
            return ValueTask.FromResult(new MessageExecutionScope(scope));
        }
    }

    public sealed record TenantProbe : IRequest<string>;

    public sealed record TenantCommand : ICommand<string>;

    public sealed record HostProbe : IRequest<string>;

    public sealed class TenantCommandAdvisor(SchemataTenant tenant, List<string> trace) : IRequestPipelineAdvisor<TenantCommand, string>
    {
        public int Order => 0;

        public async Task<string> AdviseAsync(
            AdviceContext                       ctx,
            TenantCommand                       request,
            RequestHandlerContinuation<string>  next,
            CancellationToken                   ct
        ) {
            trace.Add($"advisor:{tenant.Name}");
            return $"advised:{await next(ct)}";
        }
    }

    public sealed class TenantCommandHandler(SchemataTenant tenant, List<string> trace) : IRequestHandler<TenantCommand, string>
    {
        public Task<string> HandleAsync(TenantCommand request, AdviceContext context, CancellationToken ct) {
            trace.Add($"handler:{tenant.Name}");
            return Task.FromResult(tenant.Name!);
        }
    }

    public sealed class TenantProbeHandler(SchemataTenant tenant, List<string> handled) : IRequestHandler<TenantProbe, string>
    {
        public Task<string> HandleAsync(TenantProbe request, AdviceContext context, CancellationToken ct) {
            handled.Add(tenant.Name!);
            return Task.FromResult(tenant.Name!);
        }
    }

    public sealed class HostProbeHandler(List<string>? handled = null) : IRequestHandler<HostProbe, string>
    {
        public Task<string> HandleAsync(HostProbe request, AdviceContext context, CancellationToken ct) {
            handled?.Add("host");
            return Task.FromResult("host");
        }
    }

    private sealed class SenderPropagator : IMessageContextPropagator
    {
        public const string Key = "sender.value";

        public string? Value { get; set; }
        public bool IsTarget { get; set; }

        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            items[Key] = IsTarget ? $"target:{Value}" : Value;
        }

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct) {
            Value = items.GetValueOrDefault(Key);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScopedHostCapturePropagator(List<string> disposed) : IMessageContextPropagator, IAsyncDisposable
    {
        public const string Key = "host.capture";

        private string _value = "initial";

        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            items[Key] = _value;
        }

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct) {
            _value = $"restored:{items[Key]}";
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() {
            disposed.Add(_value);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScopedHostCollaborator : IDisposable
    {
        public bool Disposed => DisposeCount > 0;
        public int DisposeCount { get; private set; }
        public void Dispose() { DisposeCount++; }
    }

    private sealed class CollaboratorDispatcher(ScopedHostCollaborator collaborator, Action onDispose) : ICommandDispatcher, IQueryDispatcher, IDisposable
    {
        public static ScopedHostCollaborator? LastObservedCollaborator { get; private set; }

        public Task<TResponse> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
            where TRequest : IRequest<TResponse> {
            LastObservedCollaborator = collaborator;
            return Task.FromResult((TResponse)(object)"collaborator");
        }

        public Task SendAsync<TCommand>(TCommand command, CancellationToken ct = default)
            where TCommand : ICommand {
            throw new NotSupportedException();
        }

        public void Dispose() { onDispose(); }
    }

    private sealed class ProbeDispatcher(string response = "probe") : ICommandDispatcher, IQueryDispatcher
    {
        public Task<TResponse> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
            where TRequest : IRequest<TResponse> {
            return Task.FromResult((TResponse)(object)response);
        }

        public Task SendAsync<TCommand>(TCommand command, CancellationToken ct = default)
            where TCommand : ICommand {
            throw new NotSupportedException();
        }
    }
}
