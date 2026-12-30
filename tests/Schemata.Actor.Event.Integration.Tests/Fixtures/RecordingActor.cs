using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Schemata.Actor.Skeleton;
using Schemata.Dispatch;

namespace Schemata.Actor.Event.Integration.Tests.Fixtures;

/// <summary>Signals when a <see cref="RecordingActor" /> receives a non-query message.</summary>
public sealed class RecordingInbox
{
    private readonly ConcurrentDictionary<ActorId, ConcurrentQueue<IMessage>>          _history = new();
    private readonly ConcurrentDictionary<ActorId, TaskCompletionSource<IMessage>>     _waiters = new();

    public void Record(ActorId actorId, IMessage payload) {
        _history.GetOrAdd(actorId, _ => new ConcurrentQueue<IMessage>()).Enqueue(payload);
        GetWaiter(actorId).TrySetResult(payload);
    }

    public Task<IMessage> WaitAsync(ActorId actorId) => GetWaiter(actorId).Task;

    public IReadOnlyList<IMessage> MessagesFor(ActorId actorId) =>
        _history.TryGetValue(actorId, out var queue) ? queue.ToArray() : [];

    private TaskCompletionSource<IMessage> GetWaiter(ActorId actorId) =>
        _waiters.GetOrAdd(actorId, _ => new TaskCompletionSource<IMessage>(TaskCreationOptions.RunContinuationsAsynchronously));
}

/// <summary>Remembers the last payload it received, signaling <see cref="RecordingInbox" /> when registered.</summary>
public sealed class RecordingActor(RecordingInbox? inbox = null) : IActor
{
    private IMessage? _received;

    #region IActor Members

    public ValueTask OnStartedAsync(IActorContext ctx) => ValueTask.CompletedTask;

    public async ValueTask OnReceiveAsync(IActorContext ctx, Envelope envelope) {
        switch (envelope.Payload) {
            case GetReceived:
                await ctx.ReplyAsync<IMessage?>(_received);
                break;
            default:
                _received = envelope.Payload;
                inbox?.Record(ctx.Self, envelope.Payload);
                break;
        }
    }

    public ValueTask OnStoppedAsync(IActorContext ctx) => ValueTask.CompletedTask;

    public ValueTask<bool> OnFailedAsync(IActorContext ctx, Exception ex) => ValueTask.FromResult(true);

    #endregion
}
