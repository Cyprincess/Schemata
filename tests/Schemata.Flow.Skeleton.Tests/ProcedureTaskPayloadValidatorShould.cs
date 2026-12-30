using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Skeleton.Tests;

public class ProcedureTaskPayloadValidatorShould
{
    [Fact]
    public void Report_The_Procedure_And_Payload_Types_For_A_Mixed_Path() {
        var definition = PayloadFreeBranchProcess();

        var error = Assert.Single(ProcedureTaskPayloadValidator.FindErrors(definition));
        Assert.Equal("Handle", error.Task.Name);
        Assert.Equal(typeof(int), error.ExpectedPayloadType);
        Assert.Equal(typeof(int), Assert.Single(error.IncomingPayloadTypes));
    }

    [Fact]
    public void Report_No_Payload_Mismatch_For_A_Matching_Typed_Catch() {
        var start   = new FlowEvent { Name = "Start", Position = EventPosition.Start };
        var wait    = new UserTask { Name  = "Wait" };
        var gateway = new EventBasedGateway { Name = "Await" };
        var catchEv = new FlowEvent {
            Name       = "Submitted",
            Position   = EventPosition.IntermediateCatch,
            Definition = new Message<int> { Name = "submit" },
        };
        var handle = new ProcedureTask<int> { Name = "Handle", Body = (_, _, _) => ValueTask.CompletedTask };
        var end    = new FlowEvent { Name = "End", Position = EventPosition.End };

        var definition = new ProcessDefinition {
            Name     = "typed-happy-path",
            Elements = { start, wait, gateway, catchEv, handle, end },
            Flows = {
                new() { Source = start,    Target = wait },
                new() { Source = wait,     Target = gateway },
                new() { Source = gateway,  Target = catchEv },
                new() { Source = catchEv,  Target = handle },
                new() { Source = handle,   Target = end },
            },
        };
        definition.Messages.Add((Message)catchEv.Definition!);

        Assert.Empty(ProcedureTaskPayloadValidator.FindErrors(definition));
    }

    private static ProcessDefinition PayloadFreeBranchProcess() {
        var start   = new FlowEvent { Name = "Start", Position = EventPosition.Start };
        var decide  = new ExclusiveGateway { Name = "Decide" };
        var awaitGw = new EventBasedGateway { Name = "AwaitGw" };
        var catchEv = new FlowEvent {
            Name       = "Submitted",
            Position   = EventPosition.IntermediateCatch,
            Definition = new Message<int> { Name = "submit" },
        };
        var handle = new ProcedureTask<int> { Name = "Handle", Body = (_, _, _) => ValueTask.CompletedTask };
        var end    = new FlowEvent { Name = "End", Position = EventPosition.End };

        var definition = new ProcessDefinition {
            Name     = "payload-free-branch",
            Elements = { start, decide, awaitGw, catchEv, handle, end },
            Flows = {
                new() { Source = start, Target   = decide },
                new() { Source = decide, Target   = handle },
                new() { Source = decide, Target   = awaitGw, Condition = new LambdaConditionExpression { Lambda = _ => new(true) } },
                new() { Source = awaitGw, Target  = catchEv },
                new() { Source = catchEv, Target  = handle },
                new() { Source = handle, Target   = end },
            },
        };
        definition.Messages.Add((Message)catchEv.Definition!);
        return definition;
    }
}
