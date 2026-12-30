using System;
using System.Linq;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Tests.Shared;
using Xunit;

namespace Schemata.Flow.StateMachine.Tests;

public class StateMachineValidatorShould
{
    [Fact]
    public void Validate_ParallelEventDefinition_Throws() {
        var start = new FlowEvent {
            Name = "start", Position = EventPosition.Start,
            Definition = new ParallelDefinition { Name = "parallel" },
        };
        var end = new FlowEvent { Name = "end", Position = EventPosition.End };
        var definition = new ProcessDefinition {
            Elements = { start, end },
            Flows = { new() { Source = start, Target = end } },
        };

        var error = Assert.Throws<InvalidOperationException>(() => StateMachineValidator.Validate(definition));
        Assert.Contains("not supported", error.Message);
    }

    [Fact]
    public void Accept_A_Supported_Definition_And_Reject_Its_Ambiguous_Start_Path() {
        var startEvent = new FlowEvent { Name = "Start", Position = EventPosition.Start };
        var endEvent   = new FlowEvent { Name = "End", Position   = EventPosition.End };
        var task       = new NoneTask { Name  = "Task" };

        var definition = new ProcessDefinition {
            Name     = "test",
            Elements = { startEvent, endEvent, task },
            Flows = {
                new() { Source = startEvent, Target = task },
                new() { Source = task, Target       = endEvent },
            },
        };

        StateMachineValidator.Validate(definition);
        definition.Flows.Add(new() { Source = startEvent, Target = endEvent });
        AssertReason(definition, FlowResources.STATE_MACHINE_START_EVENT_OUTGOING);
    }

    [Fact]
    public void Validate_ParallelGateway_Throws() {
        var startEvent = new FlowEvent { Name       = "Start", Position = EventPosition.Start };
        var endEvent   = new FlowEvent { Name       = "End", Position   = EventPosition.End };
        var gateway    = new ParallelGateway { Name = "GW" };

        var definition = new ProcessDefinition {
            Name     = "test",
            Elements = { startEvent, endEvent, gateway },
            Flows    = {
                new() { Source = startEvent, Target = gateway },
                new() { Source = gateway, Target = endEvent },
            },
        };

        AssertReason(definition, FlowResources.STATE_MACHINE_REQUIRES_BPMN_ENGINE);
    }

    [Fact]
    public void Validate_BoundaryEvent_Throws() {
        var startEvent = new FlowEvent { Name = "Start", Position = EventPosition.Start };
        var endEvent   = new FlowEvent { Name = "End", Position   = EventPosition.End };
        var task       = new NoneTask { Name  = "Task" };
        var boundaryEvent = new FlowEvent {
            Name       = "BE",
            Position   = EventPosition.Boundary,
            AttachedTo = task,
            Interrupting = true,
        };

        var definition = new ProcessDefinition {
            Name = "test",
            Elements = {
                startEvent,
                endEvent,
                task,
                boundaryEvent,
            },
            Flows = {
                new() { Source = startEvent, Target = task },
                new() { Source = task, Target = endEvent },
            },
        };

        AssertReason(definition, FlowResources.STATE_MACHINE_BOUNDARY_OUTGOING_REQUIRED);
    }

    [Fact]
    public void Validate_ParallelEventBasedGateway_Throws() {
        var startEvent = new FlowEvent { Name = "Start", Position = EventPosition.Start };
        var gateway    = new EventBasedGateway { Name = "GW", Parallel = true };
        var catchEvent = new FlowEvent { Name = "Catch", Position = EventPosition.IntermediateCatch };
        var endEvent   = new FlowEvent { Name = "End", Position = EventPosition.End };

        var definition = new ProcessDefinition {
            Name = "test",
            Elements = {
                startEvent,
                gateway,
                catchEvent,
                endEvent,
            },
            Flows = {
                new() { Source = startEvent, Target = gateway },
                new() { Source = gateway, Target    = catchEvent },
                new() { Source = catchEvent, Target = endEvent },
            },
        };

        AssertReason(definition, FlowResources.STATE_MACHINE_REQUIRES_BPMN_ENGINE);
    }

    [Fact]
    public void Validate_IntermediateCatchNotFromEventBasedGateway_Throws() {
        var startEvent = new FlowEvent { Name = "Start", Position = EventPosition.Start };
        var catchEvent = new FlowEvent { Name = "Catch", Position = EventPosition.IntermediateCatch };
        var endEvent   = new FlowEvent { Name = "End", Position   = EventPosition.End };

        var definition = new ProcessDefinition {
            Name     = "test",
            Elements = { startEvent, catchEvent, endEvent },
            Flows = {
                new() { Source = startEvent, Target = catchEvent },
                new() { Source = catchEvent, Target = endEvent },
            },
        };

        AssertReason(definition, FlowResources.STATE_MACHINE_CATCH_EVENT_GATEWAY_REQUIRED);
    }

    [Fact]
    public void Validate_ExclusiveGatewayWithoutOutgoing_Throws() {
        var startEvent = new StartEvent { Name = "Start" };
        var route = new ExclusiveGateway { Name = "Route" };
        var gateway = new ExclusiveGateway { Name = "Gateway" };
        var endEvent = new EndEvent { Name = "End" };

        var definition = new ProcessDefinition {
            Name = "test",
            Elements = { startEvent, route, gateway, endEvent },
            Flows = {
                new() { Source = startEvent, Target = route },
                new() { Source = route, Target = gateway, Condition = new LambdaConditionExpression { Lambda = _ => new(true) } },
                new() { Source = route, Target = endEvent, IsDefault = true },
            },
        };

        AssertReason(definition, FlowResources.STATE_MACHINE_EXCLUSIVE_GATEWAY_NO_OUTGOING);
    }

    [Fact]
    public void Validate_IntermediateCatchWithoutOutgoing_Throws() {
        var startEvent = new StartEvent { Name = "Start" };
        var route = new ExclusiveGateway { Name = "Route" };
        var gateway = new EventBasedGateway { Name = "Gateway" };
        var message = new Message { Name = "submit" };
        var catchEvent = new FlowEvent { Name = "Catch", Position = EventPosition.IntermediateCatch, Definition = message };
        var endEvent = new EndEvent { Name = "End" };

        var definition = new ProcessDefinition {
            Name = "test",
            Elements = { startEvent, route, gateway, catchEvent, endEvent },
            Messages = { message },
            Flows = {
                new() { Source = startEvent, Target = route },
                new() { Source = route, Target = gateway, Condition = new LambdaConditionExpression { Lambda = _ => new(true) } },
                new() { Source = route, Target = endEvent, IsDefault = true },
                new() { Source = gateway, Target = catchEvent },
            },
        };

        AssertReason(definition, FlowResources.STATE_MACHINE_CATCH_EVENT_NO_OUTGOING);
    }

    [Fact]
    public void Validate_ActivityMultipleDirectOutgoing_Throws() {
        var startEvent = new FlowEvent { Name = "Start", Position = EventPosition.Start };
        var task       = new NoneTask { Name  = "Task" };
        var task2      = new NoneTask { Name  = "Task2" };
        var task3      = new NoneTask { Name  = "Task3" };
        var endEvent   = new FlowEvent { Name = "End", Position = EventPosition.End };

        var definition = new ProcessDefinition {
            Name = "test",
            Elements = {
                startEvent,
                task,
                task2,
                task3,
                endEvent,
            },
            Flows = {
                new() { Source = startEvent, Target = task },
                new() { Source = task, Target       = task2 },
                new() { Source = task, Target       = task3 },
                new() { Source = task2, Target      = endEvent },
                new() { Source = task3, Target      = endEvent },
            },
        };

        AssertReason(definition, FlowResources.STATE_MACHINE_ACTIVITY_MULTIPLE_DIRECT);
    }

    [Fact]
    public void Reject_Reachable_Activity_Without_An_Outgoing_Edge() {
        var startEvent = new FlowEvent { Name        = "Start", Position = EventPosition.Start };
        var endEvent   = new FlowEvent { Name        = "End", Position   = EventPosition.End };
        var gateway    = new ExclusiveGateway { Name = "GW" };
        var deadEnd    = new NoneTask { Name         = "DeadEnd" };

        var definition = new ProcessDefinition {
            Name = "test",
            Elements = {
                startEvent,
                endEvent,
                gateway,
                deadEnd,
            },
            Flows = {
                new() { Source = startEvent, Target = gateway },
                new() { Source = gateway, Target    = deadEnd },
                new() { Source = gateway, Target    = endEvent },
            },
        };

        AssertReason(definition, FlowResources.STATE_MACHINE_ACTIVITY_NO_OUTGOING);
    }

    [Fact]
    public void Reject_Typed_Procedure_With_A_Payload_Free_Path() {
        var definition = TypedCatchProcess(new() { Name = "submit" },
            new() { Name = "Handle", Body = (_, _, _) => ValueTask.CompletedTask }, includePayloadFreePath: true);

        var error = Assert.Throws<InvalidOperationException>(() => StateMachineValidator.Validate(definition));

        Assert.Contains("Typed procedure task payload mismatch: Handle.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Accept_And_Deliver_A_Matching_Typed_Catch_To_The_Procedure() {
        var message = new Message<int> { Name = "submit" };
        int? received = null;
        var definition = TypedCatchProcess(message, new() {
            Name = "Handle",
            Body = (_, payload, _) => { received = payload; return ValueTask.CompletedTask; },
        }, includePayloadFreePath: false);
        var context = FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), Mock.Of<IServiceProvider>());
        var engine = new StateMachineEngine();

        StateMachineValidator.Validate(definition);
        var started = await engine.StartAsync(definition, new() { CanonicalName = "processes/p1" }, context);
        var waiting = await engine.AdvanceAsync(definition, started.Process, started.Tokens, context);
        Assert.Equal("Await", Assert.Single(waiting.Tokens).WaitingAtName);
        var completed = await engine.DeliverAsync(definition, waiting.Process, waiting.Tokens, context, message, 42);

        Assert.Equal(42, received);
        var token = Assert.Single(completed.Tokens);
        Assert.Equal(("End", "Completed"), (token.StateName, token.State));
    }

    private static ProcessDefinition TypedCatchProcess(Message<int> message, ProcedureTask<int> handle, bool includePayloadFreePath) {
        var start = new StartEvent { Name = "Start" };
        var wait = new UserTask { Name = "Wait" };
        var gateway = new EventBasedGateway { Name = "Await" };
        var caught = new FlowEvent { Name = "Submitted", Position = EventPosition.IntermediateCatch, Definition = message };
        var end = new EndEvent { Name = "End" };
        var definition = new ProcessDefinition {
            Name = "typed-catch",
            Elements = { start, wait, gateway, caught, handle, end },
            Messages = { message },
            Flows = {
                new() { Source = start, Target = wait },
                new() { Source = wait, Target = gateway },
                new() { Source = gateway, Target = caught },
                new() { Source = caught, Target = handle },
                new() { Source = handle, Target = end },
            },
        };
        if (includePayloadFreePath) {
            var route = new ExclusiveGateway { Name = "Route" };
            definition.Elements.Remove(wait);
            definition.Elements.Add(route);
            definition.Flows[0].Target = route;
            definition.Flows[1].Source = route;
            definition.Flows[1].IsDefault = true;
            definition.Flows.Add(new() { Source = route, Target = handle, Condition = new LambdaConditionExpression { Lambda = _ => new(true) } });
        }
        return definition;
    }

    private static void AssertReason(ProcessDefinition definition, string reason) {
        var error = Assert.Throws<FailedPreconditionException>(() => StateMachineValidator.Validate(definition));
        Assert.Equal(reason, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
    }
}
