using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Core;
using Schemata.Event.Skeleton;
using Schemata.Event.Skeleton.Advisors;
using Xunit;

namespace Schemata.Event.Foundation.Integration.Tests;

/// <summary>
///     Asserts <see cref="IEventBus" /> hands publish and consume advisors explicit
///     <see cref="AdviceContext" /> instances bound to the same restored message scope.
/// </summary>
public class InProcessEventBusAdviceContextShould
{
    [Fact]
    public async Task Publish_RunsBothAdvisorStages_OnTheDispatchScopeContext() {
        var publish = new RecordingPublishAdvisor();
        var consume = new RecordingConsumeAdvisor();
        var handler = new CountingHandler();

        var services = new ServiceCollection();
        var builder  = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseEvent()
               .UseProducer(p => p.UseInProcess());
        builder.Invoke(services);
        services.AddSingleton<IEventHandler<SampleEvent>>(handler)
                .AddSingleton<IEventPublishAdvisor>(publish)
                .AddSingleton<IEventConsumeAdvisor>(consume);

        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var bus = scope.ServiceProvider.GetRequiredService<IEventBus>();

        await bus.PublishAsync(new SampleEvent());

        Assert.Equal(1, handler.Calls);
        Assert.NotNull(publish.Observed);
        Assert.NotNull(consume.Observed);
        Assert.Same(publish.Observed.ServiceProvider, consume.Observed.ServiceProvider);
        Assert.NotSame(root, publish.Observed.ServiceProvider);
        Assert.NotSame(scope.ServiceProvider, publish.Observed.ServiceProvider);
    }

    public sealed class SampleEvent : IEvent;

    private sealed class CountingHandler : IEventHandler<SampleEvent>
    {
        public int Calls { get; private set; }

        public Task HandleAsync(SampleEvent @event, IReadOnlyList<EventSubscriptionMatch> matches, AdviceContext advice, CancellationToken ct = default) {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingPublishAdvisor : IEventPublishAdvisor
    {
        public AdviceContext? Observed { get; private set; }

        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, EventContext a1, CancellationToken ct = default) {
            Observed = ctx;
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class RecordingConsumeAdvisor : IEventConsumeAdvisor
    {
        public AdviceContext? Observed { get; private set; }

        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, EventContext a1,
            IReadOnlyList<EventSubscriptionMatch> matches, CancellationToken ct = default) {
            Observed = ctx;
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
