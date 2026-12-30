using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Event.Skeleton;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Schemata.Event.Foundation.Integration.Tests;

public sealed class EventDispatchIsolationShould
{
    private static readonly TimeSpan TestDeadline = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task Keep_EventBus_In_Process_When_Only_Dispatch_RabbitMq_Is_Enabled() {
        using var broker = new BrokerPair(serviceName: "event-local-only", autoForward: true);
        var received     = new List<string>();
        using var guard = new CancellationTokenSource(TestDeadline);

        var services = new ServiceCollection();
        services.AddLogging();
        broker.ConfigureClient(services);
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .RegisterEvent<LocalProbeEvent>("local.probe.v1")
               .UseProducer(p => p.UseInProcess())
               .UseConsumer(c => c.UseInProcess())
               .UseHandler<LocalProbeEvent, LocalProbeEventHandler>();
        builder.Invoke(services);
        services.AddSingleton(received);

        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using var scope = root.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IEventBus>();
        await bus.PublishAsync(new LocalProbeEvent("in-process-only"), guard.Token);

        Assert.Equal(["in-process-only"], received);
        Assert.Empty(broker.Requests);
        Assert.Empty(broker.Bindings);
    }

    private sealed record LocalProbeEvent(string Tag) : IEvent;

    private sealed class LocalProbeEventHandler(List<string> received) : IEventHandler<LocalProbeEvent>
    {
        public Task HandleAsync(LocalProbeEvent @event, IReadOnlyList<EventSubscriptionMatch> matches,
            AdviceContext advice, CancellationToken ct = default) {
            Assert.Empty(matches);
            received.Add(@event.Tag);
            return Task.CompletedTask;
        }
    }

}
