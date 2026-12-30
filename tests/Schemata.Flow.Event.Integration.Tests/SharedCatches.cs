using Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Event.Integration.Tests;

public class SharedCatches : ProcessDefinition
{
    public SharedCatches() {
        var start        = new StartEvent { Name = "start" };
        var fork         = new ParallelGateway { Name = "fork" };
        var routeA       = new ExclusiveGateway { Name = "route-a" };
        var routeB       = new ExclusiveGateway { Name = "route-b" };
        var gateway      = new EventBasedGateway { Name = "wait" };
        var signal       = new Signal { Name = "shared-signal" };
        var message      = new Message { Name = "private-message" };
        var signalCatch  = new FlowEvent { Name = "signal", Position = EventPosition.IntermediateCatch, Definition = signal };
        var messageCatch = new FlowEvent { Name = "message", Position = EventPosition.IntermediateCatch, Definition = message };
        var end          = new EndEvent { Name = "end" };

        Elements.AddRange([start, fork, routeA, routeB, gateway, signalCatch, messageCatch, end]);
        Signals.Add(signal);
        Messages.Add(message);
        Flows.AddRange([
            new() { Source = start, Target       = fork },
            new() { Source = fork, Target        = routeA },
            new() { Source = fork, Target        = routeB },
            new() { Source = routeA, Target      = gateway, IsDefault = true },
            new() { Source = routeB, Target      = gateway, IsDefault = true },
            new() { Source = gateway, Target     = signalCatch },
            new() { Source = gateway, Target     = messageCatch },
            new() { Source = signalCatch, Target = end },
            new() { Source = messageCatch, Target = end },
        ]);
    }
}
