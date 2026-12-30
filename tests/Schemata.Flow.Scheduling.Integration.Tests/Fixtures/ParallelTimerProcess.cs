using System;
using System.Xml;
using Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Scheduling.Integration.Tests.Fixtures;

public class ParallelTimerProcess : ProcessDefinition
{
    public ParallelTimerProcess() : this(false, false) { }

    protected ParallelTimerProcess(bool reverse, bool compete, int secondHours = 2) {
        var start = new FlowEvent { Name = "start", Position = EventPosition.Start };
        FlowElement fork = compete ? new EventBasedGateway { Name = "fork" } : new ParallelGateway { Name = "fork" };
        var timerA = new FlowEvent {
            Name       = "timer-a",
            Position   = EventPosition.IntermediateCatch,
            Definition = Timer(1),
        };
        var timerB = new FlowEvent {
            Name       = "timer-b",
            Position   = EventPosition.IntermediateCatch,
            Definition = Timer(secondHours),
        };
        var taskA = new NoneTask { Name = "task-a" };
        var taskB = new NoneTask { Name = "task-b" };
        var endA  = new FlowEvent { Name = "end-a", Position = EventPosition.End };
        var endB  = new FlowEvent { Name = "end-b", Position = EventPosition.End };

        Elements.Add(start);
        Elements.Add(fork);
        Elements.Add(reverse ? timerB : timerA);
        Elements.Add(reverse ? timerA : timerB);
        Elements.Add(taskA);
        Elements.Add(taskB);
        Elements.Add(endA);
        Elements.Add(endB);

        Flows.Add(new() { Source = start, Target = fork });
        Flows.Add(new() { Source = fork, Target = reverse ? timerB : timerA });
        Flows.Add(new() { Source = fork, Target = reverse ? timerA : timerB });
        Flows.Add(new() { Source = timerA, Target = taskA });
        Flows.Add(new() { Source = timerB, Target = taskB });
        Flows.Add(new() { Source = taskA, Target = endA });
        Flows.Add(new() { Source = taskB, Target = endB });
    }

    private static TimerDefinition Timer(int hours) => new() {
        Name           = "reminder",
        TimerType      = TimerType.Duration,
        TimeExpression = XmlConvert.ToString(TimeSpan.FromHours(hours)),
    };
}

public sealed class ReversedParallelTimerProcess() : ParallelTimerProcess(true, false);
public sealed class CompetingTimerProcess() : ParallelTimerProcess(false, true);
public sealed class ReversedCompetingTimerProcess() : ParallelTimerProcess(true, true);
public sealed class IdenticalCompetingTimerProcess() : ParallelTimerProcess(false, true, 1);