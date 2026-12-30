using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Flow.Foundation.Builders;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;
using Xunit;
using CompleteActivityRequest = Schemata.Flow.Foundation.Commands.CompleteActivityRequest;
using ThrowSignalRequest = Schemata.Flow.Foundation.Commands.ThrowSignalRequest;

namespace Schemata.Flow.Foundation.Integration.Tests;

public sealed class FlowAuthorizationPipelineShould
{
    private const string Process = "processes/p1";
    private const string Token = "processes/p1/tokens/t1";

    [Fact]
    public Task Require_The_Process_Complete_Permission() =>
        AssertAuthorizedAsync<SchemataProcess, CompleteActivityRequest, ProcessSnapshot>(
            "complete", Process, principal => new(Process, null, principal), "schemata-process.complete",
            new() { Process = new() { CanonicalName = Process, State = "Completed" }, Tokens = [], Transitions = [] });

    [Fact]
    public Task Require_The_Process_Signal_Permission() =>
        AssertAuthorizedAsync<SchemataProcess, ThrowSignalRequest, IReadOnlyList<SignalDeliveryResult>>(
            "signal", null, principal => new("signal", null, null, principal), "schemata-process.signal", []);

    [Fact]
    public Task Require_The_Token_Cancel_Permission_Not_The_Process_Permission() =>
        AssertAuthorizedAsync<SchemataProcessToken, CancelTokenRequest, ProcessSnapshot>(
            "cancel", Token, principal => new(Process, Token, principal), "schemata-process-token.cancel",
            new() { Process = new() { CanonicalName = Process }, Tokens = [new() { CanonicalName = Token, State = "Cancelled" }], Transitions = [] });

    [Fact]
    public async Task Anonymously_Start_Only_When_The_Host_Entity_Allows_Start() {
        var resolver = new Mock<IPermissionResolver>(MockBehavior.Strict);
        var matcher = new Mock<IPermissionMatcher>(MockBehavior.Strict);
        var services = new ServiceCollection().AddSingleton(resolver.Object).AddSingleton(matcher.Object);
        new SchemataFlowBuilder<AnonymousProcess, SchemataProcessToken, SchemataProcessTransition,
                SchemataProcessCompensation, SchemataProcessParticipant, SchemataProcessSource, SchemataFlowEffectIntent>(new(), services)
            .WithAuthentication().WithAuthorization();
        var command = new Mock<IRequestHandler<StartProcessRequest, SchemataProcess>>(MockBehavior.Strict);
        command.Setup(value => value.HandleAsync(It.Is<StartProcessRequest>(request => request.DefinitionName == "intake" && request.Principal == null),
                    It.IsAny<AdviceContext>(), CancellationToken.None))
               .ReturnsAsync(new SchemataProcess { CanonicalName = Process, DefinitionName = "intake", State = "Running" });
        services.AddSingleton(command.Object);
        services.AddSchemataFlow<AnonymousProcess, SchemataProcessToken, SchemataProcessTransition,
            SchemataProcessCompensation, SchemataProcessParticipant, SchemataProcessSource>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var result = await dispatcher.SendAsync<ResourceMethodRequest<AnonymousProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>(
            new("start", null, new("intake", null, null, null, null, null), null), CancellationToken.None);

        Assert.Equal((Process, "intake", "Running"), (result.CanonicalName, result.DefinitionName, result.State));
        command.Verify(value => value.HandleAsync(It.Is<StartProcessRequest>(request => request.DefinitionName == "intake" && request.Principal == null),
            It.IsAny<AdviceContext>(), CancellationToken.None), Times.Once);
        command.VerifyNoOtherCalls();
        resolver.VerifyNoOtherCalls();
        matcher.VerifyNoOtherCalls();
    }

    private static async Task AssertAuthorizedAsync<TEntity, TCommand, TResponse>(
        string operation, string? name, Func<ClaimsPrincipal, TCommand> create, string permission, TResponse result
    ) where TEntity : class, ICanonicalName where TCommand : class, IRequest<TResponse> where TResponse : class {
        var allowed = Principal(permission);
        var denied = Principal(permission == "schemata-process-token.cancel" ? "schemata-process.cancel" : "unrelated.read");
        var expected = create(allowed);
        var handler = new Mock<IRequestHandler<TCommand, TResponse>>(MockBehavior.Strict);
        handler.Setup(value => value.HandleAsync(expected, It.IsAny<AdviceContext>(), CancellationToken.None)).ReturnsAsync(result);
        var services = new ServiceCollection()
                       .AddOptions()
                       .AddScoped<IPermissionResolver, DefaultPermissionResolver>()
                       .AddScoped<IPermissionMatcher, DefaultPermissionMatcher>()
                       .AddSingleton(handler.Object);
        new SchemataFlowBuilder(new(), services).WithAuthorization();
        services.AddSchemataFlow();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        await Assert.ThrowsAsync<PermissionDeniedException>(() => dispatcher.SendAsync<ResourceMethodRequest<TEntity, TCommand, TResponse>, TResponse>(
            new(operation, name, create(denied), denied), CancellationToken.None));
        var response = await dispatcher.SendAsync<ResourceMethodRequest<TEntity, TCommand, TResponse>, TResponse>(
            new(operation, name, expected, allowed), CancellationToken.None);

        Assert.Same(result, response);
        handler.Verify(value => value.HandleAsync(expected, It.IsAny<AdviceContext>(), CancellationToken.None), Times.Once);
        handler.VerifyNoOtherCalls();
    }

    private static ClaimsPrincipal Principal(string permission) => new(new ClaimsIdentity([new("role", permission)], "flow-test"));

    [Anonymous(FlowConstants.Operations.Start)]
    public sealed class AnonymousProcess : SchemataProcess;
}
