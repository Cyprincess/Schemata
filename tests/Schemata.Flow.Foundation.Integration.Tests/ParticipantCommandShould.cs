using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;
using Schemata.Tests.FlowTransport;
using Xunit;

namespace Schemata.Flow.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class ParticipantCommandShould : IAsyncLifetime
{
    private readonly EfCoreFlowFixture _fixture = new() { ConfigureServices = services => {
        new SchemataFlowBuilder(new(), services).WithAuthentication("FlowTest").WithAuthorization();
        services.AddScoped<IPermissionResolver, DefaultPermissionResolver>();
        services.AddScoped<IPermissionMatcher, DefaultPermissionMatcher>();
        services.Configure<SchemataSecurityOptions>(options => options.PermissionClaimType = "permission");
    } };

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [Fact]
    public async Task Require_Current_Token_Eligibility_And_Permission_In_The_Flow_Command() {
        var subject = "users/participant";
        var admin = Principal("users/admin", "start", "administer");
        SchemataProcess allowed;
        string token;
        using (var scope = _fixture.CreateScope()) {
            var services = scope.ServiceProvider;
            await services.GetRequiredService<IProcessRegistry>().RegisterAsync<ReplacementFlow>(configure: c => c.Name = "participants");
            var runner = services.GetRequiredService<FlowRunner>();
            allowed = await runner.StartAsync("participants", null, admin, default);
            token = (await services.GetRequiredService<IRepository<SchemataProcessToken>>().FirstOrDefaultAsync(q => q.Where(t => t.Process == allowed.CanonicalName)))!.CanonicalName!;
            await services.GetRequiredService<FlowParticipantManager>().GrantAsync(allowed.CanonicalName!, subject, ProcessParticipationKind.Participation, admin);
        }
        using (var scope = _fixture.CreateScope()) {
            var services = scope.ServiceProvider;
            var dispatcher = services.GetRequiredService<IRequestDispatcher>();
            var actor = Principal(subject, "complete");
            await Assert.ThrowsAsync<PermissionDeniedException>(() => dispatcher.SendAsync<Foundation.Commands.CompleteActivityRequest, ProcessSnapshot>(new(allowed.CanonicalName!, token, actor)));
            await services.GetRequiredService<FlowParticipantManager>().GrantAsync(allowed.CanonicalName!, subject, ProcessParticipationKind.Eligibility, admin, token);
            await Assert.ThrowsAsync<PermissionDeniedException>(() => dispatcher.SendAsync<Foundation.Commands.CompleteActivityRequest, ProcessSnapshot>(new(allowed.CanonicalName!, token, Principal(subject))));
            var result = await dispatcher.SendAsync<Foundation.Commands.CompleteActivityRequest, ProcessSnapshot>(new(allowed.CanonicalName!, token, actor));
            Assert.Equal("Second", Assert.Single(result.Tokens).StateName);
            await Assert.ThrowsAsync<PermissionDeniedException>(() => dispatcher.SendAsync<Foundation.Commands.CompleteActivityRequest, ProcessSnapshot>(new(allowed.CanonicalName!, token, actor)));
            await Assert.ThrowsAsync<UnauthenticatedException>(() => dispatcher.SendAsync<ResourceMethodRequest<SchemataProcess, Foundation.Commands.CompleteActivityRequest, ProcessSnapshot>, ProcessSnapshot>(
                new(FlowConstants.Operations.Complete, allowed.CanonicalName!, new(allowed.CanonicalName!, token, null), null)));
            var administrative = await dispatcher.SendAsync<TerminateProcessRequest, ProcessSnapshot>(new(allowed.CanonicalName!, Principal("users/admin", "terminate", "administer")));
            Assert.Equal("Terminated", administrative.Process.State);
        }
    }

    [Theory]
    [InlineData("", null, FlowResources.FLOW_PARTICIPANT_INVALID, "A participant subject and valid participation kind are required.")]
    [InlineData("users/member", "processes/approval/tokens/review", FlowResources.FLOW_PARTICIPATION_PROCESS_ONLY, "Historical participation belongs to the process.")]
    public async Task Render_The_Rejection_For_Invalid_Historical_Participation(
        string subject, string? token, string reason, string message
    ) {
        using var scope = _fixture.CreateScope();
        var manager = scope.ServiceProvider.GetRequiredService<FlowParticipantManager>();
        var administrator = Principal("users/admin", "administer");
        var previous = CultureInfo.CurrentUICulture;
        try {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr");
            var error = await Assert.ThrowsAsync<InvalidArgumentException>(() =>
                manager.GrantAsync("processes/approval", subject, ProcessParticipationKind.Participation, administrator, token));

            var response = Assert.IsType<ErrorResponse>(error.CreateErrorResponse(locale: "fr"));
            Assert.Equal(message, response.Error!.Message);
            Assert.Equal(reason, Assert.Single(response.Error.Details!.OfType<ErrorInfoDetail>()).Reason);
            Assert.Equal(message, Assert.Single(response.Error.Details!.OfType<LocalizedMessageDetail>()).Message);
        } finally {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private static ClaimsPrincipal Principal(string subject, params string[] operations) => new(new ClaimsIdentity(
        new[] { new Claim("sub", subject) }.Concat(operations.Select(op => new Claim("permission", "schemata-process." + op))), "FlowTest"));
}
