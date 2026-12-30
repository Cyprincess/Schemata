using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Event.Foundation.Entities;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Flow.Event.Handlers;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Event.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class FlowSignalSubscriptionLifetimeShould : IAsyncLifetime
{
    private readonly EfCoreFlowFixture _fixture = new() {
        ConfigureServices = services => {
            services.AddScoped<IEventSubscriptionSource, RepositoryEventSubscriptionSource>();
            services.AddScoped<IFlowCatchHandler, FlowEventCatchHandler>();
        },
    };

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task Retain_The_Signal_Subscription_Until_Its_Last_Waiting_Token_Leaves() {
        using var scope = _fixture.CreateScope();
        var services = scope.ServiceProvider;
        var registry = services.GetRequiredService<IProcessRegistry>();
        await registry.RegisterAsync<SharedCatches>(FlowConstants.Engines.Bpmn);
        var runner = services.GetRequiredService<IFlowRunner<SchemataProcess, SchemataProcessToken>>();
        var process = await runner.StartAsync(nameof(SharedCatches));
        var processName = Assert.IsType<string>(process.CanonicalName);
        var before = await ReadStateAsync();
        Assert.Equal("Waiting", before.Process.State);
        var owners = before.Tokens.Where(row => row.WaitingAtName == "wait").ToArray();
        Assert.Equal(2, owners.Length);
        var shared = Assert.Single(before.Subscriptions, row => row.EventType == "shared-signal");
        Assert.Null(shared.Token);

        var delivery = services.GetRequiredService<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>>();
        var advice = new AdviceContext(services);
        var first = await delivery.HandleAsync(
            new(processName, "private-message", new object(), owners[0].CanonicalName, new HashSet<string> { "message" }), advice);
        Assert.Equal(SignalDeliveryStatus.Delivered, first.Status);

        var partial = await ReadStateAsync();
        Assert.Equal("Waiting", partial.Process.State);
        var remaining = Assert.Single(partial.Tokens, row => row.WaitingAtName == "wait");
        Assert.Equal(owners[1].CanonicalName, remaining.CanonicalName);
        Assert.Equal("Completed", Assert.Single(partial.Tokens, row => row.CanonicalName == owners[0].CanonicalName).State);
        Assert.Equal(shared.Uid, Assert.Single(partial.Subscriptions, row => row.EventType == "shared-signal").Uid);
        Assert.Equal(remaining.CanonicalName, Assert.Single(partial.Subscriptions, row => row.EventType == "private-message").Token);

        var last = await delivery.HandleAsync(
            new(processName, "shared-signal", new object(), null, new HashSet<string> { "signal" }), advice);
        Assert.Equal(SignalDeliveryStatus.Delivered, last.Status);
        var completed = await ReadStateAsync();
        Assert.Equal("Completed", completed.Process.State);
        Assert.All(completed.Tokens, row => Assert.Null(row.WaitingAtName));
        Assert.Empty(completed.Subscriptions);

        async Task<(SchemataProcess Process, List<SchemataProcessToken> Tokens, List<SchemataEventSubscription> Subscriptions)> ReadStateAsync() {
            using var reader = _fixture.CreateScope();
            var db = reader.ServiceProvider.GetRequiredService<TestDbContext>();
            var savedProcess = await db.Processes.SingleAsync(row => row.CanonicalName == processName);
            var tokens = await db.Tokens.Where(row => row.Process == processName).ToListAsync();
            var subscriptions = await db.EventSubscriptions.Where(row => row.Target == processName).ToListAsync();
            return (savedProcess, tokens, subscriptions);
        }
    }
}
