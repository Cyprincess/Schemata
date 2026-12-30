using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public sealed class ScheduledJobKeyShould
{
    [Theory]
    [InlineData("owners.second")]
    [InlineData("OWNERS.FIRST")]
    public async Task A_Released_Key_Is_Not_An_Alias_And_Can_Fire_An_Independent_Owner(string second) {
        const string first = "owners.first";
        var owners = new ConcurrentQueue<(string JobKey, string Owner)>();
        var resolver = new Mock<IScheduledJobKeyResolver>();
        resolver.Setup(value => value.ResolveKey(typeof(ProbeJob<Primary>))).Returns(first);
        resolver.Setup(value => value.ResolveType(first)).Returns(typeof(ProbeJob<Primary>));
        var registry = new DefaultScheduledJobRegistry([resolver.Object]);
        registry.Register<ProbeJob<Primary>>();

        await using var fixture = new SchedulingFixture(configure: services => services
            .AddSingleton<IScheduledJobRegistry>(registry)
            .AddSingleton(new ProbeJob<Primary>("primary", owners))
            .AddSingleton(new ProbeJob<Replacement>("replacement", owners)));
        await fixture.InitializeAsync();
        await using var scope = fixture.Services.CreateAsyncScope();
        var provider = scope.ServiceProvider;
        var parent = new AdviceContext(provider);
        var scheduler = provider.GetRequiredService<IScheduler<SchemataJob, SchemataJobExecution>>();
        var dispatcher = provider.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
        var store = provider.GetRequiredService<IRepository<SchemataJobExecution>>();

        registry.Register<ProbeJob<Primary>>(second);
        var due = fixture.Clock.Now.AddHours(1);
        var current = await ((IScheduler)scheduler).TriggerAsync<ProbeJob<Primary>>(new() { StartTime = due }, parent, default);
        Assert.Equal(second, current.JobKey);
        await Assert.ThrowsAsync<FailedPreconditionException>(() => scheduler.TriggerAsync(new() { JobKey = first, StartTime = due }, parent, default));

        fixture.Clock.Advance(TimeSpan.FromHours(1));
        await dispatcher.DispatchPendingAsync(default);
        Assert.Equal((second, "primary"), Assert.Single(owners));
        Assert.Equal(ExecutionState.Succeeded, (await store.FirstOrDefaultAsync(row => row.Where(e => e.Uid == current.Uid)))?.State);

        registry.Register<ProbeJob<Replacement>>(first);
        var independent = await ((IScheduler)scheduler).TriggerAsync<ProbeJob<Replacement>>(
            new() { StartTime = fixture.Clock.Now }, parent, default);
        await dispatcher.DispatchPendingAsync(default);
        Assert.Equal(first, independent.JobKey);
        Assert.Equal([(second, "primary"), (first, "replacement")], owners.ToArray());
    }

    private sealed class Primary;

    private sealed class Replacement;

    private sealed class ProbeJob<TOwner>(string owner, ConcurrentQueue<(string JobKey, string Owner)> owners) : IScheduledJob
    {
        public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
            owners.Enqueue((context.JobKey!, owner));
            return Task.CompletedTask;
        }
    }
}
