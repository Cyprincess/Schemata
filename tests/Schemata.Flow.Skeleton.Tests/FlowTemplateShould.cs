using System.Collections.Generic;
using System.Linq;
using Schemata.Abstractions.Errors;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.Skeleton.Utilities;
using Xunit;

namespace Schemata.Flow.Skeleton.Tests;

public sealed class FlowTemplateShould
{
    [Fact]
    public void ColdStart_FlowDiagnostics_RequiresBpmnEngine_LocalizesSatelliteCulture() {
        var exception = FlowDiagnostics.RequiresBpmnEngine(new ParallelGateway { Name = "Fork" });

        Assert.Equal(
            "Element 'Fork' (type 'ParallelGateway') requires the BPMN engine; use UseBpmn() instead of UseStateMachine().",
            exception.Message);

        var response = Assert.IsType<ErrorResponse>(exception.CreateErrorResponse(locale: "fr"));
        Assert.Equal(
            "L'élément 'Fork' (type 'ParallelGateway') requiert le moteur BPMN ; utilisez UseBpmn() plutôt que UseStateMachine().",
            Assert.Single(response.Error!.Details!.OfType<LocalizedMessageDetail>()).Message);
    }

    [Fact]
    public void ColdStart_FlowEffectOutcomeUnknownException_RendersInvariantTemplate() {
        var exception = new FlowEffectOutcomeUnknownException(new Dictionary<string, string?> {
            ["request"] = "req-1",
            ["task"]    = "Charge",
            ["name"]    = "orders",
        });

        Assert.Equal(
            "The outcome of external effect 'req-1' recorded by task 'Charge' in process 'orders' is unknown: the external system supports neither result query nor idempotent re-issue, so the effect may or may not have happened.",
            exception.Message);
        var info = Assert.Single(Assert.IsType<ErrorResponse>(exception.CreateErrorResponse()).Error!.Details!.OfType<ErrorInfoDetail>());
        Assert.Equal(FlowConstants.ErrorReasons.FlowEffectOutcomeUnknown, info.Reason);
    }
}
