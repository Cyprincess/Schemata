#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Scheduling.Foundation.Handlers;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Tests;

[Trait("Layer", "Integration")]
public sealed class SchedulingObserverCancellationShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scheduling_Observers_Use_The_Runner_Deadline_And_Retain_Cleanup_Failure(bool unscheduling) {
        using var caller = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource();
        var cleanup = new InvalidOperationException("scope cleanup failed");
        var resource = new Mock<IAsyncDisposable>();
        resource.Setup(value => value.DisposeAsync()).Throws(cleanup);
        var observer = new Mock<IJobLifecycleObserver>();
        var job = new SchemataJob { Name = "example" };
        var observed = default(CancellationToken);
        if (unscheduling) {
            observer.Setup(value => value.OnUnscheduledAsync(job, It.IsAny<CancellationToken>()))
                    .Returns((SchemataJob _, CancellationToken token) => Cancel(token));
        } else {
            observer.Setup(value => value.OnScheduledAsync(job, It.IsAny<CancellationToken>()))
                    .Returns((SchemataJob _, CancellationToken token) => Cancel(token));
        }
        await using var services = new ServiceCollection()
            .AddScoped(_ => resource.Object)
            .AddScoped<IJobLifecycleObserver>(provider => {
                provider.GetRequiredService<IAsyncDisposable>();
                return observer.Object;
            })
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner>(provider =>
                new DeadlineRunner(provider.GetRequiredService<IMessageExecutionScopeFactory>(), deadline.Token))
            .BuildServiceProvider();
        var scheduler = new DefaultScheduler<SchemataJob, SchemataJobExecution>(services, Options.Create(new SchemataSchedulingOptions()));
        var notifications = new SchedulingHandlerSupport<SchemataJob, SchemataJobExecution>(scheduler);

        var failure = await Assert.ThrowsAsync<AggregateException>(() => unscheduling
            ? notifications.NotifyUnscheduledAsync(job, caller.Token)
            : notifications.NotifyScheduledAsync(job, caller.Token));

        Assert.Equal(deadline.Token, observed);
        Assert.False(caller.IsCancellationRequested);
        Assert.Collection(failure.InnerExceptions,
            error => Assert.Equal(deadline.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken),
            error => Assert.Same(cleanup, error));
        resource.Verify(value => value.DisposeAsync(), Times.Once);

        Task Cancel(CancellationToken token) {
            observed = token;
            deadline.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    private sealed class DeadlineRunner(IMessageExecutionScopeFactory scopes, CancellationToken deadline) : IMessageExecutionScopeRunner
    {
        public ValueTask<T> RunAsync<T>(MessageContext? context,
            Func<IServiceProvider, CancellationToken, ValueTask<T>> work, CancellationToken ct = default) =>
            new MessageExecutionScopeRunner(scopes).RunAsync(context, work, deadline);
    }
}
