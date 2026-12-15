# Actor

Build an in-memory counter that handles concurrent increments one at a time. Start with the app from [Getting started](getting-started.md). The counter uses the request contracts from [Messaging](messaging.md).

## Add the package

```shell
dotnet add package --prerelease Schemata.Actor.Foundation
```

## Define a counter actor

Add these types to your application. The command is also a valid actor request, so it needs no separate actor message interface.

```csharp
using System;
using System.Threading.Tasks;
using Schemata.Actor.Skeleton;
using Schemata.Messaging.Skeleton;

public sealed record Increment(int By) : ICommand<int>;

public sealed class CounterActor : IActor
{
    private int _count;

    public ValueTask OnStartedAsync(IActorContext ctx) => ValueTask.CompletedTask;

    public async ValueTask OnReceiveAsync(IActorContext ctx, Envelope envelope)
    {
        if (envelope.Payload is Increment increment)
        {
            _count += increment.By;
            await ctx.ReplyAsync(_count);
        }
    }

    public ValueTask OnStoppedAsync(IActorContext ctx) => ValueTask.CompletedTask;

    public ValueTask<bool> OnFailedAsync(IActorContext ctx, Exception error) => ValueTask.FromResult(true);
}
```

## Register the route

Add this registration to the existing `UseSchemata` callback. `"counter"` is the actor type; the caller chooses the key for each counter instance.

```csharp
using Microsoft.AspNetCore.Builder;

// Inside the UseSchemata callback.
schema.UseActor(actor => actor.Register<CounterActor>("counter"));
```

## Send an increment

Add a scoped service so the send uses the invocation's provider. Capture message context in that provider before sending.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Actor.Skeleton;
using Schemata.Messaging.Skeleton;

public sealed class CounterService(IActorSystem actors, IServiceProvider services)
{
    public async Task<int> IncrementAsync(string key, int by, CancellationToken ct = default)
    {
        var context = MessageContexts.Capture(services);
        var counter = await actors.GetAsync(new ActorId("counter", key));
        return await counter.AskAsync<Increment, int>(services, new Increment(by), context, ct: ct);
    }
}
```

Register the caller before building the host:

```csharp
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddScoped<CounterService>();
```

A send waits for mailbox space. An Ask also waits for the turn's reply; a Tell returns on admission. An actor callback sending to another actor passes `ctx.Services` as the invocation provider. Awaiting an Ask to its own address fails before admission.

## Verify

Inject `CounterService counters` in an endpoint or another scoped application service. In a fresh host, with no other callers to the key, run these calls from its async method:

```csharp
var first = await counters.IncrementAsync("demo", 1);
var second = await counters.IncrementAsync("demo", 2);
var other = await counters.IncrementAsync("separate", 1);
```

Expect `first` to be 1, `second` to be 3 and `other` to be 1. The counts are activation-local: a restart, stop or idle retirement discards them. The sample implements no actor-state persistence.

## Next steps

Use the [Flow actor recipe](../cookbook/actor-process-serialization.md) to serialize process writes, or enable [actor persistence](../documents/actor/overview.md#persistence-is-opt-in) for activation state.

## See also

- [Actor runtime and adapters](../documents/actor/overview.md)
- [Messaging scopes](../documents/messaging/overview.md#scoped-execution)
