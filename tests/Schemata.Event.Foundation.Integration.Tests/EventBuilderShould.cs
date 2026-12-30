using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;
using Schemata.Abstractions.Advisors;
using Schemata.Event.Skeleton;
using Xunit;

namespace Schemata.Event.Foundation.Integration.Tests;

public sealed class EventBuilderShould
{
    [Fact]
    public async Task Publish_Invokes_Both_Registered_Handlers_In_Order() {
        var observed = new List<string>();
        var services = new ServiceCollection();
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .UseProducer(p => p.UseInProcess())
               .UseHandler<TestEvent, FirstHandler>()
               .UseHandler<TestEvent, SecondHandler>();
        builder.Invoke(services);
        services.AddSingleton(observed);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new TestEvent("order-17"));

        Assert.Equal(["first:order-17", "second:order-17"], observed);
    }

    private sealed record TestEvent(string Id) : IEvent;

    private sealed class FirstHandler(List<string> observed) : IEventHandler<TestEvent>
    {
        public Task HandleAsync(TestEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            observed.Add($"first:{@event.Id}");
            return Task.CompletedTask;
        }
    }

    private sealed class SecondHandler(List<string> observed) : IEventHandler<TestEvent>
    {
        public Task HandleAsync(TestEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            observed.Add($"second:{@event.Id}");
            return Task.CompletedTask;
        }
    }
}
