using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;
using Xunit;

namespace Schemata.Event.Foundation.Integration.Tests;

public class EventCorrelationShould
{
    private const string EventName = "sample-event";
    private const string Kind      = "test";

    [Fact]
    public async Task Publish_Forwards_Ordinal_Correlation_Copy_To_Subscription_Source_And_Projects_Matches() {
        var input = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            ["order"] = "o-1",
            ["case"]  = "c-9",
        };
        IReadOnlyDictionary<string, string>? observedCorrelation = null;
        var expectedMatch = new EventSubscriptionMatch("sub-hit", Kind, EventName, "targets/hit", "tokens/t1", "step-1");

        var source = new Mock<IEventSubscriptionSource>(MockBehavior.Strict);
        source.Setup(s => s.MatchAsync(
                  It.Is<EventConsumptionScope>(scope => scope.Name == EventConsumptionScope.LocalName && scope.SubscriptionKinds.Contains(Kind)),
                  EventName,
                  It.IsAny<IReadOnlyDictionary<string, string>>(),
                  It.IsAny<CancellationToken>()))
              .Returns((EventConsumptionScope _, string _, IReadOnlyDictionary<string, string> correlation, CancellationToken _) => {
                  observedCorrelation = correlation;
                  return ValueTask.FromResult<IReadOnlyList<EventSubscriptionMatch>>([expectedMatch]);
              });

        var recorder = new RecordingDynamicHandler();
        await using var root = BuildProvider(source.Object, recorder);

        await using var scope = root.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new SampleEvent(), input);

        // Mutating the caller's dictionary after publish does not alter the captured correlation.
        input["order"] = "mutated";

        Assert.NotNull(observedCorrelation);
        Assert.Equal("o-1", observedCorrelation["order"]);
        Assert.Equal("c-9", observedCorrelation["case"]);
        Assert.False(observedCorrelation.ContainsKey("ORDER"));

        var batch = Assert.Single(recorder.Batches);
        Assert.Equal([expectedMatch], batch);
    }

    [Fact]
    public async Task Publish_Without_Correlation_Passes_Empty_Ordinal_Dictionary_To_Subscription_Source() {
        IReadOnlyDictionary<string, string>? observedCorrelation = null;
        var source = new Mock<IEventSubscriptionSource>(MockBehavior.Strict);
        source.Setup(s => s.MatchAsync(
                  It.IsAny<EventConsumptionScope>(),
                  EventName,
                  It.IsAny<IReadOnlyDictionary<string, string>>(),
                  It.IsAny<CancellationToken>()))
              .Returns((EventConsumptionScope _, string _, IReadOnlyDictionary<string, string> correlation, CancellationToken _) => {
                  observedCorrelation = correlation;
                  return ValueTask.FromResult<IReadOnlyList<EventSubscriptionMatch>>(Array.Empty<EventSubscriptionMatch>());
              });

        var recorder = new RecordingDynamicHandler();
        await using var root = BuildProvider(source.Object, recorder);

        await using var scope = root.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IEventBus>().PublishAsync(new SampleEvent());

        Assert.NotNull(observedCorrelation);
        Assert.Empty(observedCorrelation);
        Assert.Empty(recorder.Batches);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Project_Only_The_Current_Matches_In_Sequential_And_Overlapping_Consumption() {
        var hit = new EventSubscriptionMatch("sub-hit", Kind, EventName, "targets/hit", "tokens/t1", "step-1");
        var other = new EventSubscriptionMatch("sub-other", Kind, EventName, "targets/other", "tokens/t2", "step-2");
        var batches = new Dictionary<string, IReadOnlyList<EventSubscriptionMatch>>(StringComparer.Ordinal) {
            ["evt-1"] = [hit],
            ["evt-2"] = [],
            ["evt-3"] = [other],
        };
        var source = new Mock<IEventSubscriptionSource>(MockBehavior.Strict);
        source.Setup(s => s.MatchAsync(It.IsAny<EventConsumptionScope>(), EventName,
                      It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
              .Returns((EventConsumptionScope _, string _, IReadOnlyDictionary<string, string> correlation, CancellationToken _) =>
                  ValueTask.FromResult(batches[correlation["order"]]));

        var projections = new List<(string? EventId, IReadOnlyList<EventSubscriptionMatch> Matches, AdviceContext Advice)>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pause = false;
        var advisor = new Mock<IEventConsumeAdvisor>();
        advisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<EventContext>(),
                      It.IsAny<IReadOnlyList<EventSubscriptionMatch>>(), It.IsAny<CancellationToken>()))
               .Returns(async (AdviceContext advice, EventContext context, IReadOnlyList<EventSubscriptionMatch> matches, CancellationToken _) => {
                   projections.Add((context.EventId, matches, advice));
                   if (pause && context.EventId == "evt-1") {
                       entered.SetResult();
                       await release.Task;
                   }
                   return AdviseResult.Continue;
               });
        var recorder = new RecordingDynamicHandler();
        await using var root = BuildProvider(source.Object, recorder, advisor.Object);
        await using var scope = root.CreateAsyncScope();
        var consumer = scope.ServiceProvider.GetRequiredService<EventConsumer>();
        var group = new EventConsumptionScope("test", new HashSet<string>(StringComparer.Ordinal) { Kind });

        Task<EventConsumption> Consume(string id) => consumer.ConsumeAsync(
            new(new SampleEvent(), EventName, id, new Dictionary<string, string> { ["order"] = id }, null,
                static () => ReadOnlyMemory<byte>.Empty),
            group, scope.ServiceProvider);

        Assert.Equal(EventConsumptionStatus.Processed, (await Consume("evt-1")).Status);
        Assert.Equal(EventConsumptionStatus.Ignored, (await Consume("evt-2")).Status);
        Assert.Equal(EventConsumptionStatus.Processed, (await Consume("evt-3")).Status);
        Assert.Equal(new[] { "evt-1", "evt-2", "evt-3" }, projections.Select(p => p.EventId));
        Assert.Equal(new[] { "sub-hit", "sub-other" }, recorder.Batches.Select(b => Assert.Single(b).SubscriptionId));
        Assert.Same(batches["evt-2"], projections[1].Matches);
        Assert.Same(projections[0].Matches, recorder.Batches[0]);
        Assert.Same(projections[2].Matches, recorder.Batches[1]);
        Assert.Same(projections[0].Advice, recorder.Advice[0]);
        Assert.Same(projections[2].Advice, recorder.Advice[1]);
        Assert.NotSame(projections[0].Advice, projections[2].Advice);

        recorder.Batches.Clear();
        pause = true;
        var first = Consume("evt-1");
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(EventConsumptionStatus.Processed, (await Consume("evt-3")).Status);
        } finally {
            release.TrySetResult();
        }
        Assert.Equal(EventConsumptionStatus.Processed, (await first.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.Equal(new[] { "sub-other", "sub-hit" }, recorder.Batches.Select(b => Assert.Single(b).SubscriptionId));
        source.Verify(s => s.MatchAsync(group, EventName, It.IsAny<IReadOnlyDictionary<string, string>>(),
            It.IsAny<CancellationToken>()), Times.Exactly(5));
    }

    private static ServiceProvider BuildProvider(
        IEventSubscriptionSource source,
        RecordingDynamicHandler recorder,
        IEventConsumeAdvisor?    advisor = null
    ) {
        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .RegisterEvent<SampleEvent>(EventName)
               .UseProducer(p => p.UseInProcess())
               .UseConsumer(c => c.UseInProcess().MatchDynamic(Kind));
        builder.Invoke(services);
        services.AddSingleton(source);
        services.AddSingleton<IEventHandler<IEvent>>(recorder);
        if (advisor is not null) services.AddSingleton(advisor);
        return services.BuildServiceProvider();
    }

    public sealed class SampleEvent : IEvent;

    private sealed class RecordingDynamicHandler : IEventHandler<IEvent>, IDynamicEventHandler
    {
        public string SubscriptionKind => Kind;

        public List<IReadOnlyList<EventSubscriptionMatch>> Batches { get; } = [];
        public List<AdviceContext> Advice { get; } = [];

        public Task HandleAsync(IEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice,
            CancellationToken ct = default) {
            Batches.Add(matches);
            Advice.Add(advice);
            return Task.CompletedTask;
        }
    }
}
