using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Exceptions;
using Schemata.Actor.Foundation.Integration.Tests.Fixtures;
using Schemata.Actor.Foundation.Runtime;
using Schemata.Actor.Skeleton;
using Schemata.Actor.Skeleton.Entities;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

public sealed class LogicalLifetimeShould
{
    [Fact]
    public async Task Retained_Reference_Reactivates_After_Idle_And_Pending_Turn_Prevents_Collection() {
        var clock = new Mock<TimeProvider>();
        long now = 0;
        clock.Setup(value => value.GetTimestamp()).Returns(() => now);
        clock.SetupGet(value => value.TimestampFrequency).Returns(1);
        using var root = new ServiceCollection().AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>().AddScoped<ActorTurnIdentity>().BuildServiceProvider();
        var registry = new ActorRegistry();
        var state = new State();
        var props = new Props(typeof(ProbeActor), [state]);
        var system = new InProcessActorSystem<SchemataActor>(root, registry, new MessageExecutionScopeFactory(root.GetRequiredService<IServiceScopeFactory>()), Options.Create(new SchemataActorOptions()), clock.Object);
        var reference = await system.SpawnAsync(new("probe", "idle"), props);
        var first = await reference.AskAsync<Identity, Guid>(root, new());
        var activation = await system.ResolveForSendAsync(root, reference.Id, props, default);
        var blocked = reference.AskAsync<Block, Guid>(root, new()).AsTask();
        await state.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        now = 1000;
        Assert.False(activation.TryRetireIdle(TimeSpan.FromMinutes(15)));
        state.Release.SetResult();
        Assert.Equal(first, await blocked);
        await reference.AskAsync<Identity, Guid>(root, new());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true) {
            now += 1000;
            if (activation.TryRetireIdle(TimeSpan.FromMinutes(15))) break;
            deadline.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
        await activation.Completion;
        Assert.NotEqual(first, await reference.AskAsync<Identity, Guid>(root, new()));
        await system.StopAsync(reference.Id);
    }

    [Fact]
    public async Task CollectIdleAsync_Survives_Throwing_Actor_Stop_And_Continues_Collecting() {
        var callbacks = new List<(TimerCallback Callback, object? State)>();
        long now = 0;
        var clock = new Mock<TimeProvider>();
        clock.Setup(value => value.GetTimestamp()).Returns(() => now);
        clock.SetupGet(value => value.TimestampFrequency).Returns(1);
        clock.Setup(value => value.CreateTimer(It.IsAny<TimerCallback>(), It.IsAny<object?>(), It.IsAny<TimeSpan>(), It.IsAny<TimeSpan>()))
             .Returns<TimerCallback, object?, TimeSpan, TimeSpan>((callback, state, _, _) => {
                 callbacks.Add((callback, state));
                 return Mock.Of<ITimer>();
             });
        using var root = new ServiceCollection()
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .AddScoped<ActorTurnIdentity>()
            .BuildServiceProvider();
        var registry = new ActorRegistry();
        var system = new InProcessActorSystem<SchemataActor>(
            root,
            registry,
            new MessageExecutionScopeFactory(root.GetRequiredService<IServiceScopeFactory>()),
            Options.Create(new SchemataActorOptions { IdleTimeout = TimeSpan.FromSeconds(1), IdleScanInterval = TimeSpan.FromSeconds(1) }),
            clock.Object);

        var failing = await system.SpawnAsync(new("probe", "failing"), new(typeof(ThrowingStopActor)));
        var failingActivation = await system.ResolveForSendAsync(root, failing.Id, new(typeof(ThrowingStopActor)), default);

        using var cancellation = new CancellationTokenSource();
        var collector = system.CollectIdleAsync(cancellation.Token);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!failingActivation.Completion.IsCompleted) {
            deadline.Token.ThrowIfCancellationRequested();
            now += 2;
            foreach (var (callback, state) in callbacks.ToArray()) {
                callback(state);
            }

            await Task.Yield();
        }

        Assert.False(collector.IsCompleted);

        var healthy = await system.SpawnAsync(new("probe", "healthy"), new(typeof(IdentityActor)));
        var activation = await system.ResolveForSendAsync(root, healthy.Id, new(typeof(IdentityActor)), default);
        while (!activation.Completion.IsCompleted) {
            deadline.Token.ThrowIfCancellationRequested();
            now += 2;
            foreach (var (callback, state) in callbacks.ToArray()) {
                callback(state);
            }

            await Task.Yield();
        }

        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => collector);
        await system.ShutdownAsync(default);
    }

    [Fact]
    public async Task Replace_And_Cancel_Queued_Named_Reminders_Before_Turn_Execution() {
        var guard = new InMemoryReminderGuard();
        using var root = new ServiceCollection()
            .AddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>()
            .AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>()
            .AddSingleton<IActorReminderDeliveryGuard>(guard)
            .AddScoped<ActorTurnIdentity>()
            .BuildServiceProvider();
        var state  = new State();
        var props  = new Props(typeof(ProbeActor), [state]);
        var system = new InProcessActorSystem<SchemataActor>(
            root,
            new ActorRegistry(),
            new MessageExecutionScopeFactory(root.GetRequiredService<IServiceScopeFactory>()),
            Options.Create(new SchemataActorOptions()));
        var reference = await system.SpawnAsync(new("probe", "reminders"), props);
        await reference.AskAsync<Identity, Guid>(root, new());
        var blocked = reference.AskAsync<Block, Guid>(root, new()).AsTask();
        await state.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var emptyContext = new MessageContext(new Dictionary<string, string?>());
        var tickSlot     = new ActorReminder(reference.Id, "tick");
        var oldVersion   = guard.Arm(tickSlot, "jobs/tick");
        Assert.True(await reference.TellReminderAsync(root, new NamedReminder("old"), emptyContext, new(tickSlot, "jobs/tick", oldVersion)));
        var newVersion = guard.Arm(tickSlot, "jobs/tick");
        Assert.True(await reference.TellReminderAsync(root, new NamedReminder("current"), emptyContext, new(tickSlot, "jobs/tick", newVersion)));

        var cancelSlot    = new ActorReminder(reference.Id, "cancel");
        var cancelVersion = guard.Arm(cancelSlot, "jobs/cancel");
        Assert.True(await reference.TellReminderAsync(root, new NamedReminder("canceled"), emptyContext, new(cancelSlot, "jobs/cancel", cancelVersion)));
        guard.Cancel(cancelSlot);

        state.Release.SetResult();
        await blocked;
        await reference.AskAsync<Identity, Guid>(root, new());
        Assert.Equal(["current"], state.ReceivedReminders);

        // Admission after cancellation drops stale firing without entering the mailbox.
        Assert.False(await reference.TellReminderAsync(root, new NamedReminder("late"), emptyContext, new(cancelSlot, "jobs/cancel", cancelVersion)));

        // Without IActorReminders registered, context.ScheduleAsync and CancelReminderAsync report precondition errors.
        await Assert.ThrowsAsync<FailedPreconditionException>(() => reference.AskAsync<TryScheduleWithoutCapability, bool>(root, new()).AsTask());
        await Assert.ThrowsAsync<FailedPreconditionException>(() => reference.AskAsync<TryCancelWithoutCapability, bool>(root, new()).AsTask());

        await system.StopAsync(reference.Id);
    }

    public sealed record Identity : IRequest<Guid>;
    public sealed record Block : IRequest<Guid>;
    public sealed record NamedReminder(string Tag) : IMessage;
    public sealed record TryScheduleWithoutCapability : IRequest<bool>;
    public sealed record TryCancelWithoutCapability : IRequest<bool>;

    public sealed class State {
        public TaskCompletionSource Entered           { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release           { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string>         ReceivedReminders { get; } = [];
    }

    private sealed class InMemoryReminderGuard : IActorReminderDeliveryGuard
    {
        private readonly Dictionary<ActorReminder, (string Job, Guid Version, bool Active)> _slots = new();

        public Guid Arm(ActorReminder slot, string job) {
            var version = Guid.NewGuid();
            _slots[slot] = (job, version, true);
            return version;
        }

        public void Cancel(ActorReminder slot) {
            if (_slots.TryGetValue(slot, out var current)) {
                _slots[slot] = (current.Job, Guid.NewGuid(), false);
            }
        }

        public ValueTask<ActorReminderAdmission> TryAdmitAsync(ActorReminderFire fire, Func<bool> tryEnqueue, CancellationToken ct = default) {
            if (!_slots.TryGetValue(fire.Slot, out var current) || !current.Active || current.Job != fire.Job || current.Version != fire.Version) {
                return ValueTask.FromResult(ActorReminderAdmission.Stale);
            }

            return ValueTask.FromResult(tryEnqueue() ? ActorReminderAdmission.Enqueued : ActorReminderAdmission.RetryWait);
        }

        public ValueTask<bool> ShouldDeliverTurnAsync(ActorReminderFire fire, CancellationToken ct = default) {
            return ValueTask.FromResult(
                _slots.TryGetValue(fire.Slot, out var current)
                && current.Active
                && current.Job == fire.Job
                && current.Version == fire.Version);
        }
    }

    public sealed class ProbeActor(State state) : IActor {
        private readonly Guid _id = Guid.NewGuid();
        public ValueTask OnStartedAsync(IActorContext context) => ValueTask.CompletedTask;
        public async ValueTask OnReceiveAsync(IActorContext context, Envelope envelope) {
            switch (envelope.Payload) {
                case Block:
                    state.Entered.TrySetResult();
                    await state.Release.Task;
                    await context.ReplyAsync(_id);
                    break;
                case NamedReminder reminder:
                    state.ReceivedReminders.Add(reminder.Tag);
                    break;
                case TryScheduleWithoutCapability:
                    await context.ScheduleAsync(new NamedReminder("missing"), TimeSpan.Zero, "missing");
                    await context.ReplyAsync(true);
                    break;
                case TryCancelWithoutCapability:
                    await context.CancelReminderAsync(new(context.Self, "missing"));
                    await context.ReplyAsync(true);
                    break;
                default:
                    await context.ReplyAsync(_id);
                    break;
            }
        }
        public ValueTask<bool> OnFailedAsync(IActorContext context, Exception error) => new(false);
        public ValueTask OnStoppedAsync(IActorContext context) => ValueTask.CompletedTask;
    }
}
