using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Scheduling.Integration.Tests.Fixtures;

public class ReentrantGatewayTimerProcess : ProcessDefinition
{
    public ReentrantGatewayTimerProcess() : this(false) { }

    protected ReentrantGatewayTimerProcess(bool embedded) {
        var start   = new FlowEvent { Name = "start", Position = EventPosition.Start };
        var gateway = new EventBasedGateway { Name = "gateway" };
        var redo    = new Message { Name = "redo-message" };
        var redoCatch = new FlowEvent {
            Name       = "redo-catch",
            Position   = EventPosition.IntermediateCatch,
            Definition = redo,
        };
        var timerCatch = new FlowEvent {
            Name       = "timer-catch",
            Position   = EventPosition.IntermediateCatch,
            Definition = BridgeDefinitionHelpers.Timer("reentrant-timer"),
        };
        var end = new FlowEvent { Name = "end", Position = EventPosition.End };

        Messages.Add(redo);
        var elements = new FlowElement[] { start, gateway, redoCatch, timerCatch, end };
        var flows = new SequenceFlow[] {
            new() { Source = start, Target = gateway },
            new() { Source = gateway, Target = redoCatch },
            new() { Source = gateway, Target = timerCatch },
            new() { Source = redoCatch, Target = gateway },
            new() { Source = timerCatch, Target = end },
        };
        if (embedded) {
            var outerStart = new FlowEvent { Name = "outer-start", Position = EventPosition.Start };
            var subprocess = new EmbeddedSubProcess { Name = "embedded" };
            var outerEnd = new FlowEvent { Name = "outer-end", Position = EventPosition.End };
            subprocess.Children.AddRange(elements);
            subprocess.ChildFlows.AddRange(flows);
            Elements.AddRange([outerStart, subprocess, outerEnd]);
            Flows.Add(new() { Source = outerStart, Target = subprocess });
            Flows.Add(new() { Source = subprocess, Target = outerEnd });
        } else {
            Elements.AddRange(elements);
            Flows.AddRange(flows);
        }
    }
}

public sealed class NestedGatewayTimerProcess() : ReentrantGatewayTimerProcess(true);
