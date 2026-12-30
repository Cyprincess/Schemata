using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Scheduling.Foundation;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Schemata.TestFixtures;
using Xunit;

namespace Schemata.Tenancy.Dispatch.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class TenantSchedulingDispatchShould
{
    [Fact]
    public async Task Keep_Host_RabbitMq_Dispatch_When_A_Tenant_Installs_Scheduling_Execution() {
        var tenant = new SchemataTenant { Name = "tenant", Uid = Guid.NewGuid(), Timestamp = Guid.NewGuid() };
        var manager = new Mock<ITenantManager<SchemataTenant>>(MockBehavior.Strict);
        manager.Setup(catalog => catalog.FindByTenantId(tenant.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);
        var localOnly = new Mock<IRequestHandler<UnregisteredProbe, Unit>>(MockBehavior.Strict);
        using var broker = new BrokerPair(autoForward: true);

        void Compose(ServiceCollection services) {
            services.AddSingleton(manager.Object);
            services.AddSchemataScheduling<TenantJob, TenantJobExecution>();
            services.AddRequestContract<Probe, Guid>("scheduling-probe");
            new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
                .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        }

        var client = new ServiceCollection();
        Compose(client);
        broker.ConfigureClient(client);
        new SchemataTenancyBuilder<SchemataTenant>(client).UseDispatch().ForTenant((_, services, _) => {
            services.AddSchedulingExecution<TenantJob, TenantJobExecution>();
            services.AddSingleton(localOnly.Object);
        });
        await using var sender = client.BuildServiceProvider();

        var worker = new ServiceCollection();
        Compose(worker);
        broker.ConfigureWorker(worker);
        new SchemataTenancyBuilder<SchemataTenant>(worker).UseDispatch().ForTenant((_, services, _) =>
            services.AddScoped<IRequestHandler<Probe, Guid>, ProbeHandler>());
        await using var receiver = worker.BuildServiceProvider();

        var scopes = sender.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();
        await using var scope = await scopes.CreateAsync(new(tenant.Uid));
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.SendAsync(new UnregisteredProbe()));
        Assert.Contains(nameof(UnregisteredProbe), error.Message, StringComparison.Ordinal);
        Mock.Get(broker.ClientConnections).Verify(provider => provider.GetConnectionAsync(It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(broker.Requests);
        localOnly.VerifyNoOtherCalls();

        await broker.RunWorkerAsync(receiver, BrokerPair.Timeout, CancellationToken.None, async ct => {
            Assert.Equal(tenant.Uid, await dispatcher.SendAsync<Probe, Guid>(new(), ct));
            var delivered = Assert.Single(broker.Requests);
            Assert.Equal(delivered.DeliveryTag, await broker.WaitForAckAsync(delivered.DeliveryTag, BrokerPair.Timeout, ct));
        });
    }

    public sealed record UnregisteredProbe : ICommand;
    public sealed record Probe : IRequest<Guid>;

    private sealed class ProbeHandler(TenantIdentity identity) : IRequestHandler<Probe, Guid>
    {
        public Task<Guid> HandleAsync(Probe request, AdviceContext context, CancellationToken ct = default) =>
            Task.FromResult(identity.Uid ?? throw new InvalidOperationException("Expected a tenant-owned worker scope."));
    }
}
