using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Dispatch.Runtime;
using Xunit;

namespace Schemata.Dispatch.Integration.Tests;

[Trait("Layer", "Integration")]
public class MessageExecutionScopeLifecycleShould
{
    [Fact]
    public async Task RunAsync_Returns_Work_Result_After_Create_Restore_And_Dispose() {
        var events = new List<string>();
        var propagator = new Mock<IMessageContextPropagator>();
        propagator.Setup(value => value.RestoreAsync(It.IsAny<IReadOnlyDictionary<string, string?>>(), It.IsAny<IServiceProvider>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("restore")).Returns(ValueTask.CompletedTask);
        var workStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDisposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var provider = new ServiceCollection().AddSingleton(propagator.Object)
            .AddScoped(_ => new DisposalProbe(events, disposing, finishDisposal.Task, deadline.Token)).BuildServiceProvider();
        var scopes = new MessageExecutionScopeFactory(provider.GetRequiredService<IServiceScopeFactory>());
        var factory = new Mock<IMessageExecutionScopeFactory>();
        factory.Setup(value => value.CreateAsync(It.IsAny<MessageContext?>(), It.IsAny<CancellationToken>()))
            .Callback(() => events.Add("create"))
            .Returns<MessageContext?, CancellationToken>((context, ct) => scopes.CreateAsync(context, ct));
        var runner = new MessageExecutionScopeRunner(factory.Object);
        var context = new MessageContext(new Dictionary<string, string?>());

        var running = runner.RunAsync(context, async (services, ct) => {
            services.GetRequiredService<DisposalProbe>();
            events.Add("work-start");
            workStarted.SetResult();
            await finishWork.Task.WaitAsync(ct);
            events.Add("work-end");
            return 42;
        }, deadline.Token).AsTask();

        int result;
        try {
            await workStarted.Task.WaitAsync(deadline.Token);
            Assert.False(running.IsCompleted);
            Assert.Equal(["create", "restore", "work-start"], events);
            finishWork.SetResult();

            await disposing.Task.WaitAsync(deadline.Token);
            Assert.False(running.IsCompleted);
            Assert.Equal(["create", "restore", "work-start", "work-end", "dispose-start"], events);
        } finally {
            finishWork.TrySetResult();
            finishDisposal.SetResult();
            result = await running.WaitAsync(deadline.Token);
        }

        Assert.Equal(42, result);
        Assert.Equal(["create", "restore", "work-start", "work-end", "dispose-start", "dispose-end"], events);
    }

    private sealed class DisposalProbe(List<string> events, TaskCompletionSource disposing, Task finish, CancellationToken ct)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() {
            events.Add("dispose-start");
            disposing.SetResult();
            await finish.WaitAsync(ct);
            events.Add("dispose-end");
        }
    }
}
