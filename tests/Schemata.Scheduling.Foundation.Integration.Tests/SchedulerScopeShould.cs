using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public class SchedulerScopeShould
{
    [Fact]
    public async Task Root_Facade_Captures_Scoped_Propagators_Without_Root_Scope_Resolution() {
        var observed = new List<string>();
        var registry = new DefaultScheduledJobRegistry();
        registry.Register<ScopeProbeJob>("scope-probe");
        var dispatcher = new Mock<IRequestDispatcher>();
        dispatcher.Setup(d => d.SendAsync<ScheduleJobRequest<SchemataJob>, SchemataJob>(It.IsAny<ScheduleJobRequest<SchemataJob>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SchemataJob());
        dispatcher.Setup(d => d.SendAsync<UnscheduleJobRequest, Unit>(It.IsAny<UnscheduleJobRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(Unit.Value);
        dispatcher.Setup(d => d.SendAsync<TriggerJobRequest<SchemataJobExecution>, SchemataJobExecution>(
            It.IsAny<TriggerJobRequest<SchemataJobExecution>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SchemataJobExecution());
        await using var root = new ServiceCollection().AddSingleton(dispatcher.Object).AddSingleton(observed)
            .AddSingleton<IScheduledJobRegistry>(registry)
            .AddScoped<IMessageContextPropagator, ScopedPropagator>()
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var scheduler = new DefaultScheduler<SchemataJob, SchemataJobExecution>(root, Options.Create(new SchemataSchedulingOptions()));
        await scheduler.ScheduleAsync(new(), default);
        await scheduler.ScheduleAsync(new(), null, default);
        await scheduler.UnscheduleAsync("jobs/test", default);
        await scheduler.TriggerAsync<ScopeProbeJob>(new(), default);
        Assert.Equal(4, observed.FindAll(value => value == "capture-selected").Count);
        Assert.Equal(8, observed.FindAll(value => value == "restore").Count);
    }

    public sealed class ScopedPropagator(List<string> observed) : IMessageContextPropagator
    {
        private bool _restored;
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            observed.Add(_restored ? "capture-selected" : "capture-bootstrap");
            items["custom.scoped"] = "captured";
        }
        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            Assert.Equal("captured", items["custom.scoped"]);
            _restored = true;
            observed.Add("restore");
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task Every_Facade_Call_Awaits_Async_Scope_Disposal() {
        var entered = NewGate();
        var release = NewGate();
        var timeout = TimeSpan.FromSeconds(5);
        var registry = new DefaultScheduledJobRegistry();
        registry.Register<ScopeProbeJob>("scope-probe");
        var dispatcher = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        var disposable = dispatcher.As<IAsyncDisposable>();
        var disposed = 0;
        disposable.Setup(d => d.DisposeAsync()).Returns(() => DisposeAsync(() => disposed++));
        dispatcher.Setup(d => d.SendAsync<ScheduleJobRequest<SchemataJob>, SchemataJob>(It.IsAny<ScheduleJobRequest<SchemataJob>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SchemataJob());
        dispatcher.Setup(d => d.SendAsync<UnscheduleJobRequest, Unit>(It.IsAny<UnscheduleJobRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(Unit.Value);
        dispatcher.Setup(d => d.SendAsync<TriggerJobRequest<SchemataJobExecution>, SchemataJobExecution>(
            It.IsAny<TriggerJobRequest<SchemataJobExecution>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SchemataJobExecution());
        var executor = new Mock<IRequestExecutor>(MockBehavior.Strict);
        var executorDisposed = 0;
        executor.As<IAsyncDisposable>().Setup(d => d.DisposeAsync()).Returns(() => DisposeAsync(() => executorDisposed++));
        executor.Setup(e => e.StartAsync<RescheduleJobRequest<SchemataJob>, Unit>(It.IsAny<RescheduleJobRequest<SchemataJob>>(), It.IsAny<IServiceProvider>(), It.IsAny<CancellationToken>())).ReturnsAsync(Unit.Value);
        await using var services = new ServiceCollection()
            .AddSingleton<IScheduledJobRegistry>(registry)
            .AddScoped<IRequestDispatcher>(_ => dispatcher.Object)
            .AddScoped<IRequestExecutor>(_ => executor.Object)
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>().BuildServiceProvider();
        var scheduler = new DefaultScheduler<SchemataJob, SchemataJobExecution>(services, Options.Create(new SchemataSchedulingOptions()));
        await AwaitDisposalAsync(() => scheduler.ScheduleAsync(new(), CancellationToken.None));
        Assert.Equal(1, disposed);
        await AwaitDisposalAsync(() => scheduler.ScheduleAsync(new(), null, CancellationToken.None));
        Assert.Equal(2, disposed);
        await AwaitDisposalAsync(() => scheduler.UnscheduleAsync("jobs/test", CancellationToken.None));
        Assert.Equal(3, disposed);
        await AwaitDisposalAsync(() => scheduler.RescheduleAsync(new(), CancellationToken.None));
        Assert.Equal(3, disposed);
        Assert.Equal(1, executorDisposed);
        await AwaitDisposalAsync(() => scheduler.TriggerAsync<ScopeProbeJob>(new(), CancellationToken.None));
        Assert.Equal(4, disposed);
        dispatcher.Verify(d => d.SendAsync<ScheduleJobRequest<SchemataJob>, SchemataJob>(It.IsAny<ScheduleJobRequest<SchemataJob>>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        dispatcher.Verify(d => d.SendAsync<UnscheduleJobRequest, Unit>(It.IsAny<UnscheduleJobRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        dispatcher.Verify(d => d.SendAsync<TriggerJobRequest<SchemataJobExecution>, SchemataJobExecution>(It.IsAny<TriggerJobRequest<SchemataJobExecution>>(), It.IsAny<CancellationToken>()), Times.Once);
        executor.Verify(e => e.StartAsync<RescheduleJobRequest<SchemataJob>, Unit>(It.IsAny<RescheduleJobRequest<SchemataJob>>(), It.IsAny<IServiceProvider>(), It.IsAny<CancellationToken>()), Times.Once);

        async Task AwaitDisposalAsync(Func<Task> facade) {
            entered = NewGate();
            release = NewGate();
            var call = facade();
            try {
                await entered.Task.WaitAsync(timeout);
                Assert.False(call.IsCompleted);
            } finally {
                release.TrySetResult();
                await call.WaitAsync(timeout);
            }
        }

        async ValueTask DisposeAsync(Action complete) {
            entered.SetResult();
            await release.Task;
            complete();
        }

        static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ScopeProbeJob : IScheduledJob
    {
        public Task ExecuteAsync(JobContext context, Schemata.Abstractions.Advisors.AdviceContext parent, CancellationToken ct) =>
            throw new InvalidOperationException("Scope probes must not enter the job body.");
    }
}
