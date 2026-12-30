using System.Linq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Utilities;
using Xunit;

namespace Schemata.Flow.Skeleton.Tests;

public class ProcessStructureValidatorShould
{
    [Fact]
    public void Validate_MissingStartEvent_Throws() {
        var endEvent = new FlowEvent { Name = "End", Position = EventPosition.End };

        var definition = new ProcessDefinition { Name = "test", Elements = { endEvent } };

        var error = Assert.Throws<FailedPreconditionException>(() => ProcessStructureValidator.RequireSingleStartEvent(definition));
        Assert.Equal(FlowResources.STATE_MACHINE_REQUIRES_ONE_START_EVENT, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
    }

    [Fact]
    public void Validate_UnnamedElement_Throws() {
        var startEvent = new FlowEvent { Name = "Start", Position = EventPosition.Start };
        var endEvent   = new FlowEvent { Name = "End", Position   = EventPosition.End };
        var task       = new NoneTask();

        var definition = new ProcessDefinition {
            Name     = "test",
            Elements = { startEvent, endEvent, task },
            Flows = {
                new() { Source = startEvent, Target = task },
                new() { Source = task, Target       = endEvent },
            },
        };

        var error = Assert.Throws<FailedPreconditionException>(() => ProcessStructureValidator.ValidateElementNames(definition));
        Assert.Equal(FlowResources.STATE_MACHINE_ELEMENT_NAME_REQUIRED, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
    }

    [Fact]
    public void Validate_DuplicateElementName_Throws() {
        var startEvent = new FlowEvent { Name = "Start", Position = EventPosition.Start };
        var endEvent   = new FlowEvent { Name = "End", Position   = EventPosition.End };
        var task       = new NoneTask { Name  = "Task" };
        var duplicate  = new NoneTask { Name  = "Task" };

        var definition = new ProcessDefinition {
            Name     = "test",
            Elements = { startEvent, endEvent, task, duplicate },
            Flows = {
                new() { Source = startEvent, Target = task },
                new() { Source = task, Target       = duplicate },
                new() { Source = duplicate, Target  = endEvent },
            },
        };

        var error = Assert.Throws<FailedPreconditionException>(() => ProcessStructureValidator.ValidateElementNames(definition));
        Assert.Equal(FlowResources.STATE_MACHINE_DUPLICATE_ELEMENT_NAME, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
    }

    [Fact]
    public void Validate_FlowUnknownSource_Throws() {
        var startEvent  = new FlowEvent { Name  = "Start", Position = EventPosition.Start };
        var endEvent    = new FlowEvent { Name  = "End", Position   = EventPosition.End };
        var unknownTask = new NoneTask { Name   = "Unknown" };

        var definition = new ProcessDefinition {
            Name     = "test",
            Elements = { startEvent, endEvent },
            Flows = {
                new() { Source = startEvent, Target  = endEvent },
                new() { Source = unknownTask, Target = endEvent },
            },
        };

        var error = Assert.Throws<FailedPreconditionException>(() => ProcessStructureValidator.ValidateFlowIntegrity(definition));
        Assert.Equal(FlowResources.STATE_MACHINE_FLOW_UNKNOWN_SOURCE, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
    }

    [Fact]
    public void Validate_FlowUnknownTarget_Throws() {
        var startEvent  = new FlowEvent { Name  = "Start", Position = EventPosition.Start };
        var endEvent    = new FlowEvent { Name  = "End", Position   = EventPosition.End };
        var unknownTask = new NoneTask { Name   = "Unknown" };

        var definition = new ProcessDefinition {
            Name     = "test",
            Elements = { startEvent, endEvent },
            Flows = {
                new() { Source = startEvent, Target = unknownTask },
            },
        };

        var error = Assert.Throws<FailedPreconditionException>(() => ProcessStructureValidator.ValidateFlowIntegrity(definition));
        Assert.Equal(FlowResources.STATE_MACHINE_FLOW_UNKNOWN_TARGET, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
    }

    [Fact]
    public void Validate_EndEventWithOutgoing_Throws() {
        var startEvent = new FlowEvent { Name = "Start", Position = EventPosition.Start };
        var endEvent   = new FlowEvent { Name = "End", Position   = EventPosition.End };
        var task       = new NoneTask { Name  = "Task" };

        var definition = new ProcessDefinition {
            Name     = "test",
            Elements = { startEvent, endEvent, task },
            Flows = {
                new() { Source = startEvent, Target = endEvent },
                new() { Source = endEvent, Target   = task },
            },
        };

        var error = Assert.Throws<FailedPreconditionException>(() => ProcessStructureValidator.ValidateFlowIntegrity(definition));
        Assert.Equal(FlowResources.STATE_MACHINE_END_EVENT_OUTGOING, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
    }

    [Fact]
    public void UnreachableElement_Rejected() {
        var startEvent = new FlowEvent { Name = "Start", Position = EventPosition.Start };
        var endEvent   = new FlowEvent { Name = "End", Position   = EventPosition.End };
        var task       = new NoneTask { Name  = "Task" };
        var orphan     = new NoneTask { Name  = "Orphan" };

        var definition = new ProcessDefinition {
            Name = "test",
            Elements = {
                startEvent,
                endEvent,
                task,
                orphan,
            },
            Flows = {
                new() { Source = startEvent, Target = task },
                new() { Source = task, Target       = endEvent },
                new() { Source = orphan, Target = endEvent },
            },
        };

        var error = Assert.Throws<FailedPreconditionException>(() => ProcessStructureValidator.ValidateReachability(definition, startEvent));
        Assert.Equal(FlowResources.STATE_MACHINE_ELEMENT_UNREACHABLE, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
    }
}
