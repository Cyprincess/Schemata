using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Schemata.Abstractions.Entities;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Models;
using Xunit;

namespace Schemata.Flow.Skeleton.Tests;

public class EnterTaskRoutingShould
{
    [Fact]
    public void Route_Await_Edge_Declared_After_On_Enter_Through_Enter_Task() {
        var definition = new LateAwaitEdgeProcess([]);

        var enter      = definition.Elements.Single(e => e.Name == "Enter_Target");
        var catchEvent = definition.Elements.OfType<FlowEvent>()
                                   .Single(e => e.Position == EventPosition.IntermediateCatch);

        Assert.Same(enter, definition.Flows.Single(f => f.Source == catchEvent).Target);
        Assert.Same(enter, definition.Flows.Single(f => f.Target == definition.Target).Source);
    }

    [Fact]
    public void Produce_Identical_Graphs_Regardless_Of_Declaration_Order() {
        var early = new EarlyAwaitEdgeProcess([]);
        var late  = new LateAwaitEdgeProcess([]);

        Assert.Equal(
            early.AllElements.Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal).ToList(),
            late.AllElements.Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal).ToList());

        Assert.Equal(
            early.AllFlows.Select(f => $"{f.Source.Name}->{f.Target.Name}").OrderBy(n => n, StringComparer.Ordinal).ToList(),
            late.AllFlows.Select(f => $"{f.Source.Name}->{f.Target.Name}").OrderBy(n => n, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public void Route_Start_Edge_Declared_After_On_Enter_Through_Enter_Task() {
        var definition = new LateStartEdgeProcess();

        var startEvent = definition.Elements.OfType<FlowEvent>().Single(e => e.Position == EventPosition.Start);
        var outgoing   = definition.Flows.Single(f => f.Source == startEvent);

        Assert.Equal("Enter_Only", outgoing.Target.Name);
    }

    [Fact]
    public void Route_Decision_Branch_Declared_After_On_Enter_Through_Enter_Task() {
        var definition = new LateDecisionEdgeProcess();

        var gateway  = definition.Elements.OfType<ExclusiveGateway>().Single();
        var branches = definition.Flows.Where(f => f.Source == gateway).ToList();

        Assert.Contains(branches, f => f.Target.Name == "Enter_Target");
        Assert.DoesNotContain(branches, f => f.Target == definition.Target);
    }

    [Fact]
    public void Route_Boundary_Edge_Declared_After_On_Enter_Through_Enter_Task() {
        var definition = new LateBoundaryEdgeProcess();

        var boundary = definition.Elements.OfType<FlowEvent>().Single(e => e.Position == EventPosition.Boundary);
        var outgoing = definition.Flows.Single(f => f.Source == boundary);

        Assert.Equal("Enter_Target", outgoing.Target.Name);
    }

    #region Nested type: LateStartEdgeProcess

    private sealed class LateStartEdgeProcess : ProcessDefinition
    {
        public LateStartEdgeProcess() {
            this.During(Only).OnEnter((_, ct) => { ct.ThrowIfCancellationRequested(); return ValueTask.CompletedTask; }).End();
            this.Start().Go(Only);
        }

        public UserTask Only { get; init; } = null!;
    }

    #endregion

    #region Nested type: LateDecisionEdgeProcess

    private sealed class LateDecisionEdgeProcess : ProcessDefinition
    {
        public LateDecisionEdgeProcess() {
            this.During(Target).OnEnter((_, ct) => { ct.ThrowIfCancellationRequested(); return ValueTask.CompletedTask; }).End();
            this.During(Review).Decide(
                this.When<Order>(order => order.State == "paid").Go(Target),
                this.Otherwise().Go(Rejected));
            this.During(Rejected).End();
            this.Start().Go(Review);
        }

        public UserTask Review   { get; init; } = null!;
        public UserTask Target   { get; init; } = null!;
        public UserTask Rejected { get; init; } = null!;
    }

    #endregion

    #region Nested type: LateBoundaryEdgeProcess

    private sealed class LateBoundaryEdgeProcess : ProcessDefinition
    {
        public LateBoundaryEdgeProcess() {
            this.During(Target).OnEnter((_, ct) => { ct.ThrowIfCancellationRequested(); return ValueTask.CompletedTask; }).End();
            this.During(Work).OnMessage(Cancel).Go(Target);
            this.During(Work).End();
            this.Start().Go(Work);
        }

        public UserTask Work   { get; init; } = null!;
        public UserTask Target { get; init; } = null!;
        public Message  Cancel { get; init; } = null!;
    }

    #endregion

    #region Nested type: Order

    public sealed class Order : ICanonicalName
    {
        public string? State { get; set; }

        public string? Name { get; set; }

        public string? CanonicalName { get; set; }
    }

    #endregion
}
