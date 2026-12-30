using Schemata.Identity.Foundation.Integration.Tests.Fixtures;
using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Identity.Foundation;
using Schemata.Identity.Foundation.Commands;
using Schemata.Identity.Foundation.Queries;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Advisors;
using Schemata.Identity.Skeleton.Claims;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Models;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Xunit;
using AspNetIdentityResult = Microsoft.AspNetCore.Identity.IdentityResult;

namespace Schemata.Identity.Foundation.Tests;

public class IdentityEntryEquivalenceShould
{
    [Fact]
    public async Task Facade_And_Bare_Dispatcher_Share_Command_Query_And_Identity_Advice_Context() {
        var principal = new ClaimsPrincipal(
            new ClaimsIdentity([new(ClaimTypes.NameIdentifier, "alice")], "test"));
        var returnedPrincipal = new ClaimsPrincipal(new ClaimsIdentity("returned"));
        var commandAdvisor = CommandAdvisor();
        var queryAdvisor   = QueryAdvisor();
        var registerAdvisor = IdentityAdvisor<RegisterRequest, IdentityResult<ClaimsPrincipal>>(IdentityOperation.Register, principal);
        var profileAdvisor  = IdentityAdvisor<Unit, IdentityResult<ClaimsStore>>(IdentityOperation.Profile, principal);
        using var host = new IdentityHandlerTestHost(services => {
            services.AddSingleton(commandAdvisor.Object);
            services.AddSingleton(queryAdvisor.Object);
            services.AddSingleton(registerAdvisor.Object);
            services.AddSingleton(profileAdvisor.Object);
        });
        host.Users.Setup(value => value.CreateAsync(It.IsAny<SchemataUser>(), It.IsAny<string>()))
                  .ReturnsAsync(AspNetIdentityResult.Success);
        host.SignIn.Setup(value => value.CreateUserPrincipalAsync(It.IsAny<SchemataUser>()))
                   .ReturnsAsync(returnedPrincipal);
        host.Users.Setup(value => value.GetUserAsync(principal)).ReturnsAsync(new SchemataUser());
        var register = new RegisterRequest { Username = "alice", Password = "secret" };

        var facadeCommand = await host.Handler.RegisterAsync(register, principal);
        var directCommand = await host.Dispatcher.SendAsync<
            RegisterUserRequest<SchemataUser>, SignInDecision>(new(register, principal));
        var facadeQuery = await host.Handler.ProfileAsync(principal);
        var directQuery = await host.Dispatcher.SendAsync<
            GetUserProfileQuery<SchemataUser>, IdentityResult<ClaimsStore>>(new(principal));

        Assert.Same(returnedPrincipal, facadeCommand.Principal);
        Assert.Same(facadeCommand.Principal, directCommand.Principal);
        Assert.Equal(facadeQuery.Status, directQuery.Status);
        commandAdvisor.Verify(value => value.AdviseAsync(
                                  It.IsAny<AdviceContext>(),
                                  It.IsAny<RegisterUserRequest<SchemataUser>>(),
                                  It.IsAny<RequestHandlerContinuation<SignInDecision>>(),
                                  It.IsAny<CancellationToken>()), Times.Exactly(2));
        queryAdvisor.Verify(value => value.AdviseAsync(
                                It.IsAny<AdviceContext>(),
                                It.IsAny<GetUserProfileQuery<SchemataUser>>(),
                                It.IsAny<RequestHandlerContinuation<IdentityResult<ClaimsStore>>>(),
                                It.IsAny<CancellationToken>()), Times.Exactly(2));
        registerAdvisor.Verify(value => value.AdviseAsync(
                                   It.IsAny<AdviceContext>(),
                                   It.IsAny<RegisterRequest>(),
                                   It.Is<IdentityOperationExecution<IdentityResult<ClaimsPrincipal>>>(execution =>
                                       execution.Operation == IdentityOperation.Register && execution.Principal == principal),
                                   It.IsAny<CancellationToken>()), Times.Exactly(2));
        profileAdvisor.Verify(value => value.AdviseAsync(
                                  It.IsAny<AdviceContext>(),
                                  Unit.Value,
                                  It.Is<IdentityOperationExecution<IdentityResult<ClaimsStore>>>(execution =>
                                      execution.Operation == IdentityOperation.Profile && execution.Principal == principal),
                                  It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    private static Mock<IRequestPipelineAdvisor<RegisterUserRequest<SchemataUser>, SignInDecision>> CommandAdvisor() {
        var advisor = new Mock<IRequestPipelineAdvisor<RegisterUserRequest<SchemataUser>, SignInDecision>>();
        advisor.SetupGet(value => value.Order).Returns(0);
        advisor.Setup(value => value.AdviseAsync(
                          It.IsAny<AdviceContext>(),
                          It.IsAny<RegisterUserRequest<SchemataUser>>(),
                          It.IsAny<RequestHandlerContinuation<SignInDecision>>(),
                          It.IsAny<CancellationToken>()))
               .Returns((AdviceContext ctx, RegisterUserRequest<SchemataUser> _, RequestHandlerContinuation<SignInDecision> next, CancellationToken ct) => {
                   return next(ct);
               });
        return advisor;
    }

    private static Mock<IRequestPipelineAdvisor<GetUserProfileQuery<SchemataUser>, IdentityResult<ClaimsStore>>> QueryAdvisor() {
        var advisor = new Mock<IRequestPipelineAdvisor<GetUserProfileQuery<SchemataUser>, IdentityResult<ClaimsStore>>>();
        advisor.SetupGet(value => value.Order).Returns(0);
        advisor.Setup(value => value.AdviseAsync(
                          It.IsAny<AdviceContext>(),
                          It.IsAny<GetUserProfileQuery<SchemataUser>>(),
                          It.IsAny<RequestHandlerContinuation<IdentityResult<ClaimsStore>>>(),
                          It.IsAny<CancellationToken>()))
               .Returns((AdviceContext ctx, GetUserProfileQuery<SchemataUser> _, RequestHandlerContinuation<IdentityResult<ClaimsStore>> next, CancellationToken ct) => {
                   return next(ct);
               });
        return advisor;
    }

    private static Mock<IIdentityRequestAdvisor<TRequest, TResponse>> IdentityAdvisor<TRequest, TResponse>(
        IdentityOperation operation,
        ClaimsPrincipal   principal
    ) where TRequest : class
      where TResponse : class {
        var advisor = new Mock<IIdentityRequestAdvisor<TRequest, TResponse>>();
        advisor.SetupGet(value => value.Order).Returns(0);
        advisor.Setup(value => value.AdviseAsync(
                          It.IsAny<AdviceContext>(),
                          It.IsAny<TRequest>(),
                          It.Is<IdentityOperationExecution<TResponse>>(execution => execution.Operation == operation && execution.Principal == principal),
                          It.IsAny<CancellationToken>()))
               .Returns(Task.FromResult(AdviseResult.Continue));
        return advisor;
    }
}
