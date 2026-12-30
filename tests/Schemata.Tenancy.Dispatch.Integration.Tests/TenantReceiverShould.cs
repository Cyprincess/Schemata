using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation.Integration.Tests.Fixtures;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Xunit;

namespace Schemata.Tenancy.Dispatch.Integration.Tests;

[Trait("Layer", "Integration")]
public class TenantReceiverShould
{
    [Fact]
    public async Task Actual_Request_Consumer_Uses_Tenant_Handler_And_Rejects_Malformed_Redelivery() {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        using var broker = new BrokerPair();
        using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync(ct);
        var calls = new List<Guid?>();
        var services = new ServiceCollection();
        broker.ConfigureWorker(services);
        services.AddSingleton(calls);
        services.AddScoped<IRequestHandler<Probe, string>, Handler>();
        services.AddDbContextFactory<TenantCatalogDatabase>(options => options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantCatalogDatabase, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantCatalogDatabase, SchemataTenantHost>>();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch();
        services.AddRequestContract<Probe, string>("probe");
        services.Configure<SchemataTenancyOptions>(options => options.DynamicOverrides.Add((_, tenant, _) => tenant.AddScoped<IRequestHandler<Probe, string>, Handler>()));
        await using var root = services.BuildServiceProvider();
        var tenant = new SchemataTenant { Name = "receiver" };
        await using (var setup = root.CreateAsyncScope()) {
            await setup.ServiceProvider.GetRequiredService<TenantCatalogDatabase>().Database.EnsureCreatedAsync(ct);
            await setup.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>().CreateAsync(tenant, ct);
        }

        string? tenantId = tenant.Uid.ToString("D");
        var sender = new Mock<IMessageContextPropagator>();
        sender.Setup(p => p.Capture(It.IsAny<IDictionary<string, string?>>(), It.IsAny<IServiceProvider>()))
              .Callback<IDictionary<string, string?>, IServiceProvider>((items, _) => items[TenancyConstants.Messaging.TenantIdKey] = tenantId);
        var client = new ServiceCollection();
        broker.ConfigureClient(client);
        client.AddSingleton(sender.Object);
        client.AddRequestContract<Probe, string>("probe");
        await using var caller = client.BuildServiceProvider();
        await using var scope = caller.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        async Task<(Task<string> Reply, ulong RedeliveryTag)> SendAndRedeliverAsync(CancellationToken token) {
            var response = dispatcher.SendAsync<Probe, string>(new(), token);
            await broker.DeliverAsync(token);
            await broker.DropNextReplyAsync(token);
            var redeliveryTag = await broker.RedeliverLastRequestAsync(token);
            await broker.ReplyAsync(token);
            return (response, redeliveryTag);
        }

        await broker.RunWorkerAsync(root, BrokerPair.Timeout, ct, async token => {
            var (reply, redeliveryTag) = await SendAndRedeliverAsync(token);
            Assert.Equal(tenant.Uid.ToString("D"), await reply);
            var tag = Assert.Single(broker.Requests).DeliveryTag;
            Assert.NotEqual(tag, redeliveryTag);
            Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, token));
            Assert.Equal(redeliveryTag, await broker.WaitForAckAsync(redeliveryTag, BrokerPair.Timeout, token));
            Assert.Equal(new Guid?[] { tenant.Uid, tenant.Uid }, calls);
            Assert.Empty(broker.Rejections);

            tenantId = null;
            var (rejection, rejectedRedeliveryTag) = await SendAndRedeliverAsync(token);
            var failure = await Assert.ThrowsAsync<RequestDispatchException>(() => rejection);
            Assert.Equal(DispatchOutcome.Unknown, failure.Outcome);
            Assert.Contains("internal", failure.Message);
            Assert.Equal([broker.Requests[1].DeliveryTag, rejectedRedeliveryTag], broker.Rejections);
            Assert.Equal([tag, redeliveryTag], broker.Acknowledgements);
            Assert.Equal(new Guid?[] { tenant.Uid, tenant.Uid }, calls);
        });
    }

    public sealed record Probe : IRequest<string>;
    public sealed class Handler(TenantIdentity identity, List<Guid?> calls, SchemataTenant? tenant = null) : IRequestHandler<Probe, string>
    {
        public async Task<string> HandleAsync(Probe request, AdviceContext context, CancellationToken ct) {
            await Task.Yield();
            calls.Add(identity.Uid);
            Assert.Equal(tenant?.Uid, identity.Uid);
            return tenant?.Uid.ToString("D") ?? "host";
        }
    }
}
