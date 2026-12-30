using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using RabbitMQ.Client;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Dispatch.Runtime;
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

[Trait("Layer", "Integration")]
public class TenantDispatcherShould
{
    [Fact]
    public async Task Run_Tenant_Handlers_In_Their_Own_Scope_While_Retaining_Host_Handlers() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var handled = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(handled);
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        services.AddDispatch();
        services.AddSingleton<IRequestHandler<HostProbe, string>>(new HostProbeHandler(handled));
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
        services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, tenant, _) => tenant.AddScoped<IRequestHandler<TenantProbe, string>, TenantProbeHandler>()));
        await using var root = services.BuildServiceProvider();
        var (tenantA, tenantB) = await CreateTenantsAsync(root, "tenant-a", "tenant-b");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scopeA = await factory.CreateAsync(new(tenantA.Uid));
        var requestDispatcher = scopeA.ServiceProvider.GetRequiredService<IRequestDispatcher>();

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

    [Fact]
    public async Task A_Later_Host_Scope_Factory_Controls_Message_Execution() {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(TenantIdentity), TenantIdentity.Host);
        services.AddScoped<IMessageContextPropagator, SenderPropagator>();
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
        services.AddSingleton<IMessageExecutionScopeFactory>(provider =>
            new SenderTransitionFactory(provider.GetRequiredService<IServiceScopeFactory>()));
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var message = new MessageContext(new Dictionary<string, string?> { [SenderPropagator.Key] = "sender-initialized" });

        var captured = await root.GetRequiredService<IMessageExecutionScopeRunner>().RunAsync(
            message, static (scope, _) => ValueTask.FromResult(MessageContexts.Capture(scope)));

        Assert.Equal("target:sender-initialized", captured.Items[SenderPropagator.Key]);
    }

    public enum CaptureBoundary { Sender, CustomRunner, CustomFactory }

    [Theory]
    [InlineData(CaptureBoundary.Sender)]
    [InlineData(CaptureBoundary.CustomRunner)]
    [InlineData(CaptureBoundary.CustomFactory)]
    public async Task Capture_From_Opaque_Tenant_Child_Uses_The_Sender_Or_The_Bound_Transition(CaptureBoundary boundary) {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var services = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
        services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, tenant, _) => {
            tenant.AddScoped<IMessageContextPropagator, SenderPropagator>();
            if (boundary == CaptureBoundary.CustomRunner) {
                tenant.AddScoped<IMessageExecutionScopeRunner>(sp =>
                    new MessageExecutionScopeRunner(new SenderTransitionFactory(sp.GetRequiredService<IServiceScopeFactory>())));
            } else if (boundary == CaptureBoundary.CustomFactory) {
                tenant.AddSchemataScheduling();
                tenant.AddSingleton<IMessageExecutionScopeFactory>(sp =>
                    new SenderTransitionFactory(sp.GetRequiredService<IServiceScopeFactory>()));
            }
        }));
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var sender = scope.ServiceProvider.GetServices<IMessageContextPropagator>().OfType<SenderPropagator>().Single();
        sender.Value = "sender-initialized";

        var captured = await MessageContexts.CaptureAsync(new OpaqueSender(scope.ServiceProvider));

        Assert.Equal(boundary == CaptureBoundary.Sender ? "sender-initialized" : "target:sender-initialized", captured.Items[SenderPropagator.Key]);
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
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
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
    public async Task Publish_Tenant_Identity_On_Each_RabbitMQ_Request() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        string?                      observedExchange   = null;
        string?                      observedRoutingKey = null;
        var                          observedTenantIds  = new List<string?>();
        IAsyncBasicConsumer?         replyConsumer      = null;

        var dpServices = new ServiceCollection();
        dpServices.AddDataProtection()
                  .SetApplicationName("Schemata.TenantDispatcherTest")
                  .UseEphemeralDataProtectionProvider();
        await using var dpHost = dpServices.BuildServiceProvider();
        var dpProvider         = dpHost.GetRequiredService<IDataProtectionProvider>();
        var serviceChannel     = dpProvider.CreateProtector("Schemata.Dispatch.RabbitMq.v1").CreateProtector("tenancy-test");
        var requestProtector   = serviceChannel.CreateProtector("request");
        var replyProtector     = serviceChannel.CreateProtector("reply");

        var channel = new Mock<IChannel>();
        channel.SetupGet(c => c.IsOpen).Returns(true);
        channel.Setup(c => c.BasicConsumeAsync(
                       "amq.rabbitmq.reply-to", true, It.IsAny<string>(), It.IsAny<bool>(),
                       It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>>(),
                       It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
               .Callback<string, bool, string, bool, bool, IDictionary<string, object?>?, IAsyncBasicConsumer, CancellationToken>(
                   (_, _, _, _, _, _, consumer, _) => replyConsumer = consumer)
               .ReturnsAsync("consumer-tag");
        channel.Setup(c => c.ExchangeDeclareAsync(
                       It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                       It.IsAny<IDictionary<string, object?>>(), It.IsAny<bool>(), It.IsAny<bool>(),
                       It.IsAny<CancellationToken>()))
               .Returns(Task.CompletedTask);
        channel.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(channel.Object);

        var services = new ServiceCollection();
        var handled  = new List<string>();
        services.AddSingleton(handled);
        services.AddSingleton(dpProvider);
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(connection.Object);
        services.AddSingleton(connections.Object);
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(o => o.ServiceName = "tenancy-test");
        services.AddRequestContract<TenantProbe, string>("tenant-probe");
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
        services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, tenant, _) => tenant.AddScoped<IRequestHandler<TenantProbe, string>, TenantProbeHandler>()));
        await using var root = services.BuildServiceProvider();

        channel.Setup(c => c.BasicPublishAsync<BasicProperties>(
                       It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                       It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
               .Returns(async (string exchange, string routingKey, bool _, BasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken ct) => {
                   observedExchange   = exchange;
                   observedRoutingKey = routingKey;
                   Assert.True(properties.Headers is null || !properties.Headers.ContainsKey(MessageContextHeaders.Prefix + TenancyConstants.Messaging.TenantIdKey));

                   var correlationId = properties.CorrelationId
                    ?? throw new InvalidOperationException("The dispatcher must publish a correlation id.");
                   using var doc = JsonDocument.Parse(requestProtector.Unprotect(body.ToArray()));
                   var tenantId  = doc.RootElement.GetProperty("Context").GetProperty("Items").GetProperty(TenancyConstants.Messaging.TenantIdKey).GetString();
                   observedTenantIds.Add(tenantId);

                   var replyJson = JsonSerializer.SerializeToUtf8Bytes(new {
                       Contract      = doc.RootElement.GetProperty("Contract").GetString(),
                       CorrelationId = correlationId,
                       Deadline      = doc.RootElement.GetProperty("Deadline").GetDateTimeOffset(),
                       Body          = new { Value = "broker" },
                       Error         = (object?)null,
                   });
                   await replyConsumer!.HandleBasicDeliverAsync(
                       "consumer-tag", 1, false, string.Empty, "amq.rabbitmq.reply-to",
                       new BasicProperties { CorrelationId = correlationId, ContentType = "application/octet-stream" },
                       replyProtector.Protect(replyJson), ct);
               });

        var (tenantA, tenantB) = await CreateTenantsAsync(root, "tenant-a", "tenant-b");
        Assert.NotNull(tenantB);
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scopeA = await factory.CreateAsync(new(tenantA.Uid));
        await using var scopeB = await factory.CreateAsync(new(tenantB.Uid));
        var dispatcherA = scopeA.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var dispatcherB = scopeB.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        Assert.Equal("broker", await dispatcherA.SendAsync<TenantProbe, string>(new()));
        Assert.Equal("broker", await dispatcherB.SendAsync<TenantProbe, string>(new()));
        Assert.Equal("broker", await dispatcherA.SendAsync<TenantProbe, string>(new()));
        Assert.Equal("schemata.requests", observedExchange);
        Assert.Equal("tenant-probe", observedRoutingKey);
        Assert.Equal([tenantA.Uid.ToString("D"), tenantB.Uid.ToString("D"), tenantA.Uid.ToString("D")], observedTenantIds);
        Assert.Empty(handled);

        Assert.Null(scopeA.ServiceProvider.GetService<InProcessRequestDispatcher>());
        var executor = scopeA.ServiceProvider.GetRequiredService<IRequestExecutor>();
        Assert.Equal("tenant-a", await executor.StartAsync<TenantProbe, string>(new(), scopeA.ServiceProvider, default));
    }

    [Fact]
    public async Task Execute_Tenant_Handlers_And_Advisors_With_Default_Dispatch() {
        var trace = new List<string>();
        await using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var services = TenantCommandServices(database, trace);
        services.AddDispatch();
        await using var root = services.BuildServiceProvider();
        var (tenant, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();
        await using var scope = await factory.CreateAsync(new(tenant.Uid));

        var result = await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                                .SendAsync<TenantCommand, string>(new());

        Assert.Equal("advised:tenant-a", result);
        Assert.Equal(["advisor:tenant-a", "handler:tenant-a"], trace);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_Unregistered_Tenant_Command_Regardless_Of_Registration_Order(bool dispatchFirst) {
        var trace = new List<string>();
        await using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var services = TenantCommandServices(database, trace);
        var connections = new Mock<IRabbitMqConnectionProvider>(MockBehavior.Strict);
        services.AddSingleton(connections.Object);
        services.AddRabbitMqTransport();
        if (dispatchFirst) {
            services.AddDispatch();
        }

        services.AddRabbitMqRequestDispatcher(_ => { });
        services.AddDispatch();
        services.AddDispatch();

        await using var root = services.BuildServiceProvider();
        var (tenant, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();
        await using var scope = await factory.CreateAsync(new(tenant.Uid));
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dispatcher.SendAsync<TenantCommand, string>(new()));

        Assert.Contains(nameof(TenantCommand), error.Message);
        Assert.Empty(trace);
        connections.Verify(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private static IServiceCollection TenantCommandServices(SqliteConnection database, List<string> trace) {
        var services = new ServiceCollection();
        services.AddSingleton(trace);
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch().ForTenant((_, tenant, _) => {
            tenant.AddScoped<IRequestPipelineAdvisor<TenantCommand, string>, TenantCommandAdvisor>();
            tenant.AddScoped<IRequestHandler<TenantCommand, string>, TenantCommandHandler>();
        });
        return services;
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
        services.AddDispatch();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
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
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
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
        services.AddDispatch();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var resolved = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.IsNotType<InProcessRequestDispatcher>(resolved);
        Assert.Equal("probe", await resolved.SendAsync<HostProbe, string>(new()));
        Assert.Null(scope.ServiceProvider.GetService<InProcessRequestDispatcher>());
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
        services.AddRabbitMqRequestDispatcher(_ => { });
        services.AddRequestContract<TenantProbe, string>("tenant-probe");
        services.AddScoped<IRequestDispatcher>(_ => custom);
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var resolved = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.IsNotType<InProcessRequestDispatcher>(resolved);
        Assert.Equal("custom", await resolved.SendAsync<HostProbe, string>(new()));
        Assert.Null(scope.ServiceProvider.GetService<InProcessRequestDispatcher>());
    }

    [Fact]
    public async Task Run_Local_Tenant_Handler_When_Host_Has_A_Keyed_Override() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        services.AddKeyedScoped<IRequestDispatcher>("custom", (_, _) => new ProbeDispatcher("custom"));
        services.AddSingleton(new List<string>());
        services.AddDispatch();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch().ForTenant(
            (_, tenant, _) => tenant.AddScoped<IRequestHandler<TenantProbe, string>, TenantProbeHandler>());
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var custom = scope.ServiceProvider.GetRequiredKeyedService<IRequestDispatcher>("custom");
        Assert.Equal("tenant-a", await dispatcher.SendAsync<TenantProbe, string>(new()));
        Assert.Equal("custom", await custom.SendAsync<TenantProbe, string>(new()));
    }

    [Fact]
    public async Task Leave_Public_Dispatcher_Unregistered_In_Tenant_Without_A_Host_Dispatcher() {
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();

        var services = new ServiceCollection();
        services.AddDbContextFactory<TenantStorageShould.Database>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantStorageShould.Database, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantStorageShould.Database, SchemataTenantHost>>();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var isService = scope.ServiceProvider.GetRequiredService<IServiceProviderIsService>();
        Assert.False(isService.IsService(typeof(IRequestDispatcher)));
        Assert.Null(scope.ServiceProvider.GetService<IRequestDispatcher>());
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
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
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
        services.AddSingleton(new List<string>());
        services.AddDispatch();
        services.AddScoped<IRequestDispatcher>(_ => new ProbeDispatcher("custom"));
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch().ForTenant(
            (_, tenant, _) => tenant.AddScoped<IRequestHandler<TenantProbe, string>, TenantProbeHandler>());
        await using var root = services.BuildServiceProvider();

        var (tenantA, _) = await CreateTenantsAsync(root, "tenant-a");
        var factory = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using var scope = await factory.CreateAsync(new(tenantA.Uid));
        var responses = new List<string>();
        foreach (var dispatcher in scope.ServiceProvider.GetServices<IRequestDispatcher>()) {
            responses.Add(await dispatcher.SendAsync<TenantProbe, string>(new()));
        }

        Assert.Equal(["tenant-a", "custom"], responses);
    }

    [Fact]
    public async Task Retry_A_Failed_Custom_Rebind_And_Dispose_The_Reused_Dispatcher() {
        await using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync();
        var services = TenantCommandServices(database, []);
        var hostDispatcher = new ProbeDispatcher("host");
        var failed = false;
        var disposed = 0;
        var factory = new Mock<IRequestDispatcherScopeFactory>();
        factory.Setup(f => f.Matches(hostDispatcher)).Returns(true);
        factory.Setup(f => f.Create(It.IsAny<IServiceProvider>())).Returns((IServiceProvider provider) => {
            if (provider.GetService<SchemataTenant>() is not { } tenant) {
                return hostDispatcher;
            }

            if (!failed) {
                failed = true;
                throw new InvalidOperationException("Tenant dispatcher unavailable");
            }

            var rebound = new Mock<IRequestDispatcher>();
            rebound.As<IAsyncDisposable>().Setup(d => d.DisposeAsync()).Callback(() => disposed++).Returns(ValueTask.CompletedTask);
            rebound.Setup(d => d.SendAsync<HostProbe, string>(It.IsAny<HostProbe>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(tenant.Name!);
            return rebound.Object;
        });
        services.AddSingleton(factory.Object);
        services.AddDispatch();
        await using var root = services.BuildServiceProvider();
        var (tenant, _) = await CreateTenantsAsync(root, "tenant-a");
        var scopes = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();

        await using (var scope = await scopes.CreateAsync(new(tenant.Uid))) {
            var provider = scope.ServiceProvider;
            var error = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IRequestDispatcher>());
            Assert.Equal("Tenant dispatcher unavailable", error.Message);
            var dispatcher = provider.GetRequiredService<IRequestDispatcher>();
            Assert.Equal("tenant-a", await dispatcher.SendAsync<HostProbe, string>(new()));
            Assert.Same(dispatcher, provider.GetRequiredService<IRequestDispatcher>());
            Assert.Equal(0, disposed);
        }

        Assert.Equal(1, disposed);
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

        public MessageContext BindToCurrentScope(IServiceProvider scope, MessageContext saved) => saved;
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

    private sealed class CollaboratorDispatcher(ScopedHostCollaborator collaborator, Action onDispose) : IRequestDispatcher, IDisposable
    {
        public static ScopedHostCollaborator? LastObservedCollaborator { get; private set; }

        public Task<TResponse> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
            where TRequest : IRequest<TResponse> {
            LastObservedCollaborator = collaborator;
            return Task.FromResult((TResponse)(object)"collaborator");
        }

        public void Dispose() { onDispose(); }
    }

    private sealed class ProbeDispatcher(string response = "probe") : IRequestDispatcher
    {
        public Task<TResponse> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
            where TRequest : IRequest<TResponse> {
            return Task.FromResult((TResponse)(object)response);
        }
    }
}
