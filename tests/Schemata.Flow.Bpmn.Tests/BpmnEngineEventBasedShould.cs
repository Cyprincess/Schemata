using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Bpmn.Tests;

public class BpmnEngineEventBasedShould
{
    [Fact]
    public async Task Keep_Business_State_On_StateName_When_Parking_At_Event_Based_Gateway() {
        var definition = ExclusiveEventBased();
        var process    = NewProcess(definition.Name);
        var engine     = new BpmnEngine();

        var started = await engine.StartAsync(definition, process, CancellationToken.None);
        var parked  = await engine.AdvanceAsync(definition, started.Process, started.Tokens, null, CancellationToken.None);

        var token = Assert.Single(parked.Tokens);
        Assert.Equal("Waiting", token.State);
        Assert.Equal("src", token.StateName);
        Assert.Equal("eb", token.WaitingAtName);
        Assert.Equal("Waiting", parked.Process.State);
    }

    [Fact]
    public async Task TriggerAsync_MatchingSignal_RoutesTokenAlongCatch() {
        var (definition, approvedSignal, rejectedSignal) = ExclusiveEventBasedWithEvents();
        var process                                       = NewProcess(definition.Name);
        var engine                                        = new BpmnEngine();

        var started = await engine.StartAsync(definition, process, CancellationToken.None);
        var parked  = await engine.AdvanceAsync(definition, started.Process, started.Tokens, null, CancellationToken.None);
        var routed  = await engine.TriggerAsync(definition, parked.Process, parked.Tokens, approvedSignal, null, null, CancellationToken.None);

        var token = Assert.Single(routed.Tokens);
        Assert.Equal("approved-task", token.StateName);
        Assert.Equal("Active", token.State);

        Assert.DoesNotContain(routed.Tokens, t => t.StateName == "rejected-task");
        _ = rejectedSignal;
    }

    [Fact]
    public async Task TriggerAsync_UnknownTrigger_ThrowsInvalidArgument() {
        var (definition, _, _) = ExclusiveEventBasedWithEvents();
        var process            = NewProcess(definition.Name);
        var engine             = new BpmnEngine();

        var started = await engine.StartAsync(definition, process, CancellationToken.None);
        var parked  = await engine.AdvanceAsync(definition, started.Process, started.Tokens, null, CancellationToken.None);
        var bogus   = new Signal { Name = "nobody-listens" };

        await Assert.ThrowsAsync<InvalidArgumentException>(async () =>
            await engine.TriggerAsync(definition, parked.Process, parked.Tokens, bogus, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task TriggerAsync_TokenNotWaiting_ThrowsInvalidArgument() {
        var (definition, approvedSignal, _) = ExclusiveEventBasedWithEvents();
        var process                          = NewProcess(definition.Name);
        var engine                           = new BpmnEngine();

        var started = await engine.StartAsync(definition, process, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidArgumentException>(async () =>
            await engine.TriggerAsync(definition, started.Process, started.Tokens, approvedSignal, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task TriggerAsync_ParallelGateway_SpawnsTokenPerMatchingCatch() {
        var (definition, signal) = ParallelEventBasedDefinition();
        var process              = NewProcess(definition.Name);
        var engine               = new BpmnEngine();

        var started = await engine.StartAsync(definition, process, CancellationToken.None);
        var parked  = await engine.AdvanceAsync(definition, started.Process, started.Tokens, null, CancellationToken.None);
        var routed  = await engine.TriggerAsync(definition, parked.Process, parked.Tokens, signal, null, null, CancellationToken.None);

        var active = routed.Tokens.Where(t => t.State == "Active").Select(t => t.StateName).OrderBy(s => s).ToList();
        Assert.Equal(new[] { "branch-a", "branch-b" }, active);

        Assert.Contains(routed.Transitions, t => t.Kind == TransitionKind.Fork);
    }

    [Theory]
    [InlineData("catch-a", "branch-a")]
    [InlineData("catch-b", "branch-b")]
    public async Task Parallel_Gateway_Consumes_Only_The_Explicitly_Selected_Catch(string element, string branch) {
        var (definition, signal) = ParallelEventBasedDefinition();
        var engine = new BpmnEngine();
        var process = NewProcess(definition.Name);
        var context = BpmnEngineTestExtensions.Context([]);
        var started = await engine.StartAsync(definition, process, context);
        var parked = await engine.AdvanceAsync(definition, process, started.Tokens, context);
        var matches = await engine.FindTriggerTargetsAsync(definition, process, parked.Tokens, context, signal);
        Assert.Equal(["catch-a", "catch-b"], matches.Select(target => target.ElementName).Order());
        var target = Assert.Single(matches, candidate => candidate.ElementName == element);
        Assert.Same(signal, target.Definition);

        var routed = await engine.TriggerAsync(definition, process, parked.Tokens, context, signal, [(target, null)]);

        Assert.Equal(branch, Assert.Single(routed.Tokens, token => token.State == "Active").StateName);
        Assert.Equal(branch, Assert.Single(routed.Transitions, change => change.Kind == TransitionKind.Move).Posterior);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reject_A_Selected_Catch_That_Does_Not_Match_The_Firing(bool parallel) {
        var (definition, approved, rejected) = ExclusiveEventBasedWithEvents(parallel);
        var engine = new BpmnEngine();
        var process = NewProcess(definition.Name);
        var context = BpmnEngineTestExtensions.Context([]);
        var started = await engine.StartAsync(definition, process, context);
        var parked = await engine.AdvanceAsync(definition, process, started.Tokens, context);
        var token = Assert.Single(parked.Tokens);
        var approvedTargets = await engine.FindTriggerTargetsAsync(definition, process, parked.Tokens, context, approved);
        var rejectedTargets = await engine.FindTriggerTargetsAsync(definition, process, parked.Tokens, context, rejected);
        var wrong = Assert.Single(rejectedTargets);
        FlowTriggerTarget[] selected = parallel ? [Assert.Single(approvedTargets), wrong] : [wrong];
        var before = (process.State, token.State, token.StateName, token.WaitingAtName);

        await Assert.ThrowsAsync<InvalidArgumentException>(
            () => engine.TriggerAsync(definition, process, parked.Tokens, context, approved,
                selected.Select(target => (target, (object?)null)).ToArray()).AsTask());

        Assert.Equal(before, (process.State, token.State, token.StateName, token.WaitingAtName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Parallel_Gateway_Rejects_Duplicate_Or_Unrelated_Catch_Before_Evaluating_Any_Guard(bool duplicate) {
        var (definition, signal) = ParallelEventBasedDefinition();
        var elsewhere = new FlowEvent {
            Name = "elsewhere", Position = EventPosition.IntermediateCatch, Definition = signal,
        };
        definition.Elements.Add(elsewhere);
        definition.Flows.Single(flow => flow.Source.Name == "catch-a").Condition = new LambdaConditionExpression {
            Lambda = _ => throw new System.InvalidOperationException("Invalid selections must be rejected before guards run."),
        };
        var engine = new BpmnEngine();
        var process = NewProcess(definition.Name);
        var context = BpmnEngineTestExtensions.Context([]);
        var started = await engine.StartAsync(definition, process, context);
        var parked = await engine.AdvanceAsync(definition, process, started.Tokens, context);
        var matches = await engine.FindTriggerTargetsAsync(definition, process, parked.Tokens, context, signal);
        var first = Assert.Single(matches, target => target.ElementName == "catch-a");
        var invalid = duplicate ? first : new FlowTriggerTarget(first.TokenName, "elsewhere", signal);

        await Assert.ThrowsAsync<InvalidArgumentException>(() =>
            engine.TriggerAsync(definition, process, parked.Tokens, context, signal, [(first, null), (invalid, null)]).AsTask());

        var token = Assert.Single(parked.Tokens);
        Assert.Equal(("Waiting", "src", "eb"), (token.State, token.StateName, token.WaitingAtName));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Distinguish_Missing_Route_From_Refused_Guard_Without_Leaving_The_Wait(bool decision, bool guarded) {
        var signal = new Signal { Name = "accept" };
        var start = new StartEvent { Name = "start" };
        var wait = new FlowEvent { Name = "wait", Position = EventPosition.IntermediateCatch, Definition = signal };
        var gateway = new ExclusiveGateway { Name = "decision" };
        var end = new EndEvent { Name = "end" };
        var definition = new ProcessDefinition { Name = "catch-route", Elements = { start, wait, end } };
        definition.Flows.Add(new() { Source = start, Target = wait });
        if (decision) {
            definition.Elements.Add(gateway);
            definition.Flows.Add(new() { Source = wait, Target = gateway });
        }

        if (guarded) {
            definition.Flows.Add(new() {
                Source = decision ? gateway : wait,
                Target = end,
                Condition = new LambdaConditionExpression { Lambda = _ => new(false) },
            });
        }

        var engine = new BpmnEngine();
        var process = NewProcess(definition.Name);
        var started = await engine.StartAsync(definition, process, CancellationToken.None);
        if (guarded) {
            await Assert.ThrowsAsync<FlowTriggerConditionNotMetException>(() => FireAsync());
        } else {
            var failure = await Assert.ThrowsAsync<FailedPreconditionException>(() => FireAsync());
            Assert.NotNull(failure.Details);
            var detail = Assert.Single(failure.Details.OfType<ErrorInfoDetail>());
            Assert.Equal(FlowResources.STATE_MACHINE_EXCLUSIVE_GATEWAY_NO_OUTGOING, detail.Reason);
            Assert.NotNull(detail.Metadata);
            Assert.Equal(decision ? "decision" : "wait", detail.Metadata["name"]);
        }

        var token = Assert.Single(started.Tokens);
        Assert.Equal(("Waiting", "Waiting", "wait"), (process.State, token.State, token.WaitingAtName));

        async Task FireAsync() => await engine.TriggerAsync(definition, process, started.Tokens, signal, null, null, CancellationToken.None);
    }

    [Fact]
    public async Task Exclusive_Gateway_Rejects_Two_Selected_Catches_Before_Leaving_The_Wait() {
        var (definition, signal) = ParallelEventBasedDefinition(parallel: false);
        var engine = new BpmnEngine();
        var process = NewProcess(definition.Name);
        var context = BpmnEngineTestExtensions.Context([]);
        var started = await engine.StartAsync(definition, process, context);
        var parked = await engine.AdvanceAsync(definition, process, started.Tokens, context);
        var matches = await engine.FindTriggerTargetsAsync(definition, process, parked.Tokens, context, signal);

        Assert.Equal(2, matches.Count);
        await Assert.ThrowsAsync<InvalidArgumentException>(
            () => engine.TriggerAsync(definition, process, parked.Tokens, context, signal,
                matches.Select(target => (target, (object?)null)).ToArray()).AsTask());
        Assert.Equal("eb", Assert.Single(parked.Tokens).WaitingAtName);
        Assert.Equal("Waiting", process.State);
    }

    [Fact]
    public async Task Surface_Gateway_Name_When_Process_Starts_Into_Await() {
        var definition = EventBasedDirectlyAfterStart();
        var process    = NewProcess(definition.Name);
        var engine     = new BpmnEngine();

        var started = await engine.StartAsync(definition, process, CancellationToken.None);

        var token = Assert.Single(started.Tokens);
        Assert.Equal("Waiting", token.State);
        Assert.Equal("eb", token.StateName);
    }

    [Fact]
    public void BpmnValidator_EventBasedGatewayWithoutOutgoing_Throws() {
        var start    = new FlowEvent { Name = "start", Position = EventPosition.Start };
        var gateway  = new EventBasedGateway { Name = "eb" };
        var endEvent = new FlowEvent { Name = "end", Position = EventPosition.End };
        var route = new NoneTask { Name = "route" };
        var definition = new ProcessDefinition {
            Name     = "broken-eventbased",
            Elements = { start, route, gateway, endEvent },
            Flows = {
                new() { Source = start, Target = route },
                new() { Source = route, Target = endEvent },
                new() { Source = route, Target = gateway },
            },
        };

        var error = Assert.Throws<FailedPreconditionException>(() => BpmnValidator.Validate(definition));
        Assert.Equal("STATE_MACHINE_EXCLUSIVE_GATEWAY_NO_OUTGOING", Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
    }

    [Fact]
    public void BpmnValidator_EventBasedGatewayOutgoingTargetMustBeIntermediateCatch_Throws() {
        var start    = new FlowEvent { Name = "start", Position = EventPosition.Start };
        var gateway  = new EventBasedGateway { Name = "eb" };
        var direct   = new NoneTask { Name = "task" };
        var endEvent = new FlowEvent { Name = "end", Position = EventPosition.End };
        var definition = new ProcessDefinition {
            Name     = "wrong-target-eventbased",
            Elements = { start, gateway, direct, endEvent },
            Flows = {
                new() { Source = start, Target = gateway },
                new() { Source = gateway, Target = direct },
                new() { Source = direct, Target = endEvent },
            },
        };

        Assert.Throws<FailedPreconditionException>(() => BpmnValidator.Validate(definition));
    }

    private static ProcessDefinition ExclusiveEventBased() {
        var start         = new FlowEvent { Name = "start", Position = EventPosition.Start };
        var src           = new NoneTask { Name = "src" };
        var gateway       = new EventBasedGateway { Name = "eb" };
        var approvedCatch = new FlowEvent { Name = "approved-catch", Position = EventPosition.IntermediateCatch };
        var rejectedCatch = new FlowEvent { Name = "rejected-catch", Position = EventPosition.IntermediateCatch };
        var endApproved   = new FlowEvent { Name = "end-a", Position = EventPosition.End };
        var endRejected   = new FlowEvent { Name = "end-r", Position = EventPosition.End };

        return new() {
            Name     = "exclusive-eventbased",
            Elements = { start, src, gateway, approvedCatch, rejectedCatch, endApproved, endRejected },
            Flows = {
                new() { Source = start, Target = src },
                new() { Source = src, Target = gateway },
                new() { Source = gateway, Target = approvedCatch },
                new() { Source = gateway, Target = rejectedCatch },
                new() { Source = approvedCatch, Target = endApproved },
                new() { Source = rejectedCatch, Target = endRejected },
            },
        };
    }

    private static (ProcessDefinition definition, Signal approved, Signal rejected) ExclusiveEventBasedWithEvents(bool parallel = false) {
        var approved = new Signal { Name = "approved" };
        var rejected = new Signal { Name = "rejected" };

        var start         = new FlowEvent { Name = "start", Position = EventPosition.Start };
        var src           = new NoneTask { Name = "src" };
        var gateway       = new EventBasedGateway { Name = "eb", Parallel = parallel };
        var approvedCatch = new FlowEvent {
            Name = "approved-catch",
            Position   = EventPosition.IntermediateCatch,
            Definition = approved,
        };
        var rejectedCatch = new FlowEvent {
            Name = "rejected-catch",
            Position   = EventPosition.IntermediateCatch,
            Definition = rejected,
        };
        var approvedTask = new NoneTask { Name = "approved-task" };
        var rejectedTask = new NoneTask { Name = "rejected-task" };
        var endApproved  = new FlowEvent { Name = "end-a", Position = EventPosition.End };
        var endRejected  = new FlowEvent { Name = "end-r", Position = EventPosition.End };

        var definition = new ProcessDefinition {
            Name     = "exclusive-eventbased",
            Elements = { start, src, gateway, approvedCatch, rejectedCatch, approvedTask, rejectedTask, endApproved, endRejected },
            Flows = {
                new() { Source = start, Target = src },
                new() { Source = src, Target = gateway },
                new() { Source = gateway, Target = approvedCatch },
                new() { Source = gateway, Target = rejectedCatch },
                new() { Source = approvedCatch, Target = approvedTask },
                new() { Source = rejectedCatch, Target = rejectedTask },
                new() { Source = approvedTask, Target = endApproved },
                new() { Source = rejectedTask, Target = endRejected },
            },
        };

        return (definition, approved, rejected);
    }

    private static (ProcessDefinition definition, Signal signal) ParallelEventBasedDefinition(bool parallel = true) {
        var signal = new Signal { Name = "broadcast" };

        var start    = new FlowEvent { Name = "start", Position = EventPosition.Start };
        var src      = new NoneTask { Name = "src" };
        var gateway  = new EventBasedGateway { Name = "eb", Parallel = parallel };
        var catchA   = new FlowEvent {
            Name = "catch-a",
            Position   = EventPosition.IntermediateCatch,
            Definition = signal,
        };
        var catchB = new FlowEvent {
            Name = "catch-b",
            Position   = EventPosition.IntermediateCatch,
            Definition = signal,
        };
        var branchA = new NoneTask { Name = "branch-a" };
        var branchB = new NoneTask { Name = "branch-b" };
        var endA    = new FlowEvent { Name = "end-a", Position = EventPosition.End };
        var endB    = new FlowEvent { Name = "end-b", Position = EventPosition.End };

        var definition = new ProcessDefinition {
            Name     = "parallel-eventbased",
            Elements = { start, src, gateway, catchA, catchB, branchA, branchB, endA, endB },
            Flows = {
                new() { Source = start, Target = src },
                new() { Source = src, Target = gateway },
                new() { Source = gateway, Target = catchA },
                new() { Source = gateway, Target = catchB },
                new() { Source = catchA, Target = branchA },
                new() { Source = catchB, Target = branchB },
                new() { Source = branchA, Target = endA },
                new() { Source = branchB, Target = endB },
            },
        };

        return (definition, signal);
    }

    private static ProcessDefinition EventBasedDirectlyAfterStart() {
        var start    = new FlowEvent { Name = "start", Position = EventPosition.Start };
        var gateway  = new EventBasedGateway { Name = "eb" };
        var catchA   = new FlowEvent { Name = "catch-a", Position = EventPosition.IntermediateCatch };
        var catchB   = new FlowEvent { Name = "catch-b", Position = EventPosition.IntermediateCatch };
        var endA     = new FlowEvent { Name = "end-a", Position = EventPosition.End };
        var endB     = new FlowEvent { Name = "end-b", Position = EventPosition.End };

        return new() {
            Name     = "eventbased-after-start",
            Elements = { start, gateway, catchA, catchB, endA, endB },
            Flows = {
                new() { Source = start, Target = gateway },
                new() { Source = gateway, Target = catchA },
                new() { Source = gateway, Target = catchB },
                new() { Source = catchA, Target = endA },
                new() { Source = catchB, Target = endB },
            },
        };
    }

    private static SchemataProcess NewProcess(string definitionName) {
        return new() {
            Name           = "p1",
            CanonicalName  = "processes/p1",
            DefinitionName = definitionName,
        };
    }
}
