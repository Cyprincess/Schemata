using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation.Advisors;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Foundation.Tests;

public sealed class FlowDefinitionErrorsShould
{
    [Theory]
    [InlineData("en-US")]
    [InlineData("fr")]
    public async Task Report_The_Absent_Definition_Version_When_Projecting_A_Bound_Source(string locale) {
        var advisor = new AdviceSourceProjection<Schemata.Flow.Skeleton.Entities.SchemataProcess>(Mock.Of<IProcessRegistry>());
        var process = new Schemata.Flow.Skeleton.Entities.SchemataProcess {
            CanonicalName = "processes/p1", DefinitionName = "approval", DefinitionVersion = "2",
        };
        var error = await Assert.ThrowsAsync<FailedPreconditionException>(() => advisor.AdviseAsync(new(Mock.Of<IServiceProvider>()),
            new() { Snapshot = new() { Process = process, Tokens = [], Transitions = [] }, Token = TokenSnapshotFactory.From(process), UnitOfWork = Mock.Of<IUnitOfWork>() },
            new() { CanonicalName = "processes/source" }));

        var response = Assert.IsType<ErrorResponse>(error.CreateErrorResponse(locale: locale));
        Assert.Equal("FAILED_PRECONDITION", response.Error!.Status);
        var details = response.Error.Details!;
        var info = Assert.Single(details.OfType<ErrorInfoDetail>());
        Assert.Equal(FlowResources.FLOW_DEFINITION_VERSION_NOT_REGISTERED, info.Reason);
        Assert.Equal("approval", info.Metadata!["name"]);
        Assert.Equal("2", info.Metadata["version"]);
        Assert.Equal("Process definition 'approval@2' is not registered.", response.Error.Message);
        Assert.Equal("Process definition 'approval@2' is not registered.", Assert.Single(details.OfType<LocalizedMessageDetail>()).Message);
    }

    [Fact]
    public async Task Report_The_Definition_Name_In_The_Requested_Locale() {
        var loader = new FlowSourceLoader(Mock.Of<IResourceTypeResolver>(), Mock.Of<IProcessRegistry>(), Mock.Of<IServiceProvider>());

        var error = await Assert.ThrowsAsync<NotFoundException>(() => loader.CreateRequestAsync("approval", "orders/one",
            new StartProcessOptions { DefinitionVersion = "1" }, null, default).AsTask());

        var response = Assert.IsType<ErrorResponse>(error.CreateErrorResponse(locale: "fr"));
        Assert.Equal("Process definition 'approval' is not registered.", response.Error!.Message);
        Assert.Equal(FlowResources.PROCESS_NOT_REGISTERED, Assert.Single(response.Error.Details!.OfType<ErrorInfoDetail>()).Reason);
        Assert.Equal("La définition de processus 'approval' n'est pas inscrite.",
            Assert.Single(response.Error.Details!.OfType<LocalizedMessageDetail>()).Message);
    }

    [Fact]
    public async Task Report_A_Required_Exact_Version_With_The_Invariant_Fallback() {
        var registry = new ProcessRegistry(Mock.Of<IServiceProvider>(MockBehavior.Strict));
        var previous = CultureInfo.CurrentUICulture;
        try {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr");
            var error = await Assert.ThrowsAsync<InvalidArgumentException>(() => registry.RegisterAsync(
                new ProcessConfiguration { Name = "approval", Version = "latest" }).AsTask());

            var response = Assert.IsType<ErrorResponse>(error.CreateErrorResponse(locale: "fr"));
            Assert.Equal("An exact process definition version is required.", response.Error!.Message);
            Assert.Equal(FlowResources.FLOW_DEFINITION_VERSION_REQUIRED, Assert.Single(response.Error.Details!.OfType<ErrorInfoDetail>()).Reason);
            Assert.Equal("An exact process definition version is required.",
                Assert.Single(response.Error.Details!.OfType<LocalizedMessageDetail>()).Message);
        } finally {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
