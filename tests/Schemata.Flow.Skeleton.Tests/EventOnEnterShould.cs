using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Models;
using Xunit;

namespace Schemata.Flow.Skeleton.Tests;

public class EventOnEnterShould
{

    [Fact]
    public void Insert_Procedure_Task_Before_End_Event() {
        var definition = new EndEnterProcess([]);

        var enter = definition.Elements.OfType<ProcedureTask>().Single(t => t.Name == "Enter_Finish");

        Assert.Same(enter, definition.Flows.Single(f => f.Target == definition.Finish).Source);
        Assert.Contains(definition.Flows, f => f.Source == definition.Work && f.Target == enter);
    }

    [Fact]
    public void Insert_Procedure_Task_On_Catch_Outgoing() {
        var definition = new CatchEnterProcess([]);

        var catchEvent = definition.Elements.OfType<FlowEvent>()
                                   .Single(e => e.Position == EventPosition.IntermediateCatch);
        var enter = definition.Elements.OfType<ProcedureTask>().Single(t => t.Name.StartsWith("Enter_Catch"));

        Assert.Same(enter, definition.Flows.Single(f => f.Source == catchEvent).Target);
        Assert.Contains(definition.Flows, f => f.Source == enter && f.Target == definition.Done);
    }

}
