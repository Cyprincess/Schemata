using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.Skeleton.Utilities;
using Xunit;

namespace Schemata.Flow.Tests;

[Trait("Category", "Unit")]
public sealed class FlowTemplateShould
{
    [Trait("Layer", "Unit")]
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

    [Trait("Layer", "Unit")]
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

    [Trait("Layer", "Unit")]
    [Theory]
    [InlineData("en-US")]
    [InlineData("fr")]
    public void VersionRegistrationFailure_RendersNamedArguments_AndRetainsBusinessReason(string locale) {
        LocalizedMessageFormatter.Register(FlowResources.ResourceManager);
        var error = new FailedPreconditionException(FlowResources.FLOW_DEFINITION_VERSION_NOT_REGISTERED,
            new Dictionary<string, string?> { ["version"] = "2", ["name"] = "approval" });
        var response = Assert.IsType<ErrorResponse>(error.CreateErrorResponse(locale: locale));
        Assert.Equal("Process definition 'approval@2' is not registered.", response.Error!.Message);
        Assert.Equal("FAILED_PRECONDITION", response.Error.Status);
        var details = response.Error.Details;
        Assert.NotNull(details);
        var info = Assert.Single(details.OfType<ErrorInfoDetail>());
        Assert.Equal(FlowResources.FLOW_DEFINITION_VERSION_NOT_REGISTERED, info.Reason);
        Assert.Equal("approval", info.Metadata!["name"]);
        Assert.Equal("2", info.Metadata["version"]);
        Assert.Equal("Process definition 'approval@2' is not registered.", Assert.Single(details.OfType<LocalizedMessageDetail>()).Message);
    }

    [Trait("Layer", "Unit")]
    [Theory]
    [InlineData(FlowResources.FLOW_DEFINITION_VERSION_REQUIRED, "An exact process definition version is required.")]
    [InlineData(FlowResources.FLOW_PARTICIPANT_INVALID, "A participant subject and valid participation kind are required.")]
    [InlineData(FlowResources.FLOW_PARTICIPATION_PROCESS_ONLY, "Historical participation belongs to the process.")]
    public void FrameworkRejection_RendersBusinessTemplate_InvariantUnderUntranslatedSatelliteCulture(string key, string expected) {
        LocalizedMessageFormatter.Register(FlowResources.ResourceManager);
        var previous = CultureInfo.CurrentUICulture;
        try {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr");
            var error = new InvalidArgumentException(key);
            var response = Assert.IsType<ErrorResponse>(error.CreateErrorResponse(locale: "fr"));
            Assert.Equal(expected, response.Error!.Message);
            var details = response.Error.Details;
            Assert.NotNull(details);
            Assert.Equal(key, Assert.Single(details.OfType<ErrorInfoDetail>()).Reason);
            Assert.Equal(expected, Assert.Single(details.OfType<LocalizedMessageDetail>()).Message);
        } finally {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public void ProcessNotRegistered_RendersFrenchSatelliteTranslation() {
        LocalizedMessageFormatter.Register(FlowResources.ResourceManager);
        var error = new FailedPreconditionException(
            FlowResources.PROCESS_NOT_REGISTERED,
            new Dictionary<string, string?> { ["name"] = "approval" });

        var response = Assert.IsType<ErrorResponse>(error.CreateErrorResponse(locale: "fr"));

        Assert.Equal("Process definition 'approval' is not registered.", response.Error!.Message);
        Assert.Equal(
            "La définition de processus 'approval' n'est pas inscrite.",
            Assert.Single(response.Error.Details!.OfType<LocalizedMessageDetail>()).Message);
    }
}
