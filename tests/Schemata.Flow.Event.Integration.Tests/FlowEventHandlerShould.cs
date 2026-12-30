using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Flow.Event.Features;
using Schemata.Flow.Event.Handlers;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Xunit;

namespace Schemata.Flow.Event.Integration.Tests;

/// <summary>
///     The event bridge groups matched Flow projections by (Target, Token, EventType) and starts
///     <see cref="DeliverMatchedCatchRequest" /> through the local executor in restored scopes.
/// </summary>
public class FlowEventHandlerShould
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Layer", "Integration")]
    public async Task Deliver_To_Matched_Bridge_And_Consumer_CatchAll_In_Either_Registration_Order(bool consumerFirst) {
        const string name = "sig";
        const string target = "processes/p1";
        var notice = new Notice();
        var consumption = new EventConsumptionScope(EventConsumptionScope.LocalName,
            new HashSet<string>(StringComparer.Ordinal) { FlowConstants.EventSubscriptions.Kind });
        var source = new Mock<IEventSubscriptionSource>();
        source.Setup(value => value.MatchAsync(consumption, name,
                  It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync([new("flow:processes/p1:catch:broadcast", FlowConstants.EventSubscriptions.Kind,
                  name, target, null, "catch")]);
        var registry = new Mock<IEventTypeRegistry>();
        registry.Setup(value => value.Resolve(name)).Returns(typeof(Notice));
        var sent = new List<DeliverMatchedCatchRequest>();
        var delivery = new Mock<IRequestHandler<DeliverMatchedCatchRequest, SignalDeliveryResult>>();
        delivery.Setup(value => value.HandleAsync(It.IsAny<DeliverMatchedCatchRequest>(),
                    It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                .Callback<DeliverMatchedCatchRequest, AdviceContext, CancellationToken>((request, _, _) => sent.Add(request))
                .ReturnsAsync(new SignalDeliveryResult(target, SignalDeliveryStatus.Delivered));
        var consumer = new Mock<IEventHandler<IEvent>>();
        consumer.Setup(value => value.HandleAsync(notice, It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(),
                    It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddSingleton<EventConsumer>();
        services.AddSingleton(source.Object);
        services.AddSingleton(registry.Object);
        services.AddSingleton(delivery.Object);
        if (consumerFirst) services.AddSingleton(consumer.Object);
        var feature = new SchemataFlowEventFeature();
        feature.ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), Mock.Of<IWebHostEnvironment>());
        feature.ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), Mock.Of<IWebHostEnvironment>());
        if (!consumerFirst) services.AddSingleton(consumer.Object);
        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();

        var eventConsumer = scope.ServiceProvider.GetRequiredService<EventConsumer>();
        var context = new EventContext(notice, name, "sig-1", null, null, static () => ReadOnlyMemory<byte>.Empty);
        await eventConsumer.ConsumeAsync(context, consumption, scope.ServiceProvider, CancellationToken.None);

        var request = Assert.Single(sent);
        Assert.Equal((target, name, (string?)null), (request.ProcessCanonicalName, request.EventName, request.Token));
        Assert.Same(notice, request.Payload);
        Assert.Equal("catch", Assert.Single(request.Elements));
        consumer.Verify(value => value.HandleAsync(notice, It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(),
            It.IsAny<AdviceContext>(), CancellationToken.None), Times.Once);
    }


    public sealed class Notice : IEvent;

}
