using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Event.Skeleton;
using Xunit;

namespace Schemata.Event.Foundation.Integration.Tests;

/// <summary>
///     Event publication and consumption must never resolve or broadcast through the public
///     <see cref="IRequestDispatcher" />.
/// </summary>
public class EventBusWithoutRequestDispatcherShould
{
    [Fact]
    public async Task Publish_Without_Resolving_Public_RequestDispatcher() {
        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .UseProducer(p => p.UseInProcess());
        builder.Invoke(services);

        services.AddScoped<IRequestDispatcher>(_ => throw new InvalidOperationException("IRequestDispatcher must not be resolved."));
        var handler  = new Mock<IEventHandler<OrderPlaced>>();
        var observer = new Mock<IEventLifecycleObserver>();
        services.AddSingleton(handler.Object);
        services.AddSingleton(observer.Object);

        await using var root  = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IEventBus>();

        await bus.PublishAsync(new OrderPlaced());

        handler.Verify(h => h.HandleAsync(It.IsAny<OrderPlaced>(), It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Once);
        observer.Verify(o => o.OnPublishedAsync(It.IsAny<EventContext>(), It.IsAny<CancellationToken>()), Times.Once);
        observer.Verify(o => o.OnConsumedAsync(
            It.IsAny<EventContext>(),
            It.Is<EventConsumption>(r => r.Status == EventConsumptionStatus.Processed && r.Group == EventConsumptionScope.LocalName),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    public sealed class OrderPlaced : IEvent;
}
