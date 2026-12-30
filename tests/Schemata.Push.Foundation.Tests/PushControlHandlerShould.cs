using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Handlers;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Xunit;

namespace Schemata.Push.Foundation.Tests;

[Trait("Layer", "Unit")]
public sealed class PushControlHandlerShould
{
    [Theory]
    [InlineData(PushPolicies.Create)]
    [InlineData(PushPolicies.List)]
    [InlineData(PushPolicies.Delete)]
    public async Task Subscription_Action_Requires_A_Resolved_Owner(string policy) {
        var principal = Principal();
        var owners    = new Mock<IPushOwnerResolver>();
        owners.Setup(resolver => resolver.Resolve(principal)).Returns((string?)null);
        var executor = new Mock<IRequestExecutor>(MockBehavior.Strict);
        var handler  = new PushControlHandler(owners.Object, executor.Object);

        await Assert.ThrowsAsync<UnauthenticatedException>(() => Invoke(handler, policy, principal));

        executor.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(PushPolicies.Create, "", "key")]
    [InlineData(PushPolicies.Create, "provider", " ")]
    [InlineData(PushPolicies.Delete, "", "")]
    [InlineData(PushPolicies.Delete, " ", "")]
    public async Task Mutation_Rejects_A_Missing_Identifier_Before_Dispatch(string policy, string providerOrReference, string key) {
        var principal = Principal();
        var owners    = new Mock<IPushOwnerResolver>();
        owners.Setup(resolver => resolver.Resolve(principal)).Returns("owners/one");
        var executor = new Mock<IRequestExecutor>(MockBehavior.Strict);
        var handler  = new PushControlHandler(owners.Object, executor.Object);

        await Assert.ThrowsAsync<InvalidArgumentException>(() => policy == PushPolicies.Create
            ? (Task)handler.HandleAsync(new CreatePushControlRequest(principal, providerOrReference, key), TestAdvice)
            : handler.HandleAsync(new DeletePushControlRequest(principal, providerOrReference, Guid.NewGuid(), Guid.NewGuid()), TestAdvice));

        executor.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Create_Denies_When_Provider_Has_No_Personal_Subscription_Control_Policy() {
        var principal = Principal();
        var owners    = new Mock<IPushOwnerResolver>();
        owners.Setup(resolver => resolver.Resolve(principal)).Returns("owners/one");
        var executor = new Mock<IRequestExecutor>(MockBehavior.Strict);
        var handler  = new PushControlHandler(owners.Object, executor.Object);

        await Assert.ThrowsAsync<PermissionDeniedException>(() =>
            handler.HandleAsync(new CreatePushControlRequest(principal, "webhooks", "endpoint-1"), TestAdvice));

        executor.VerifyNoOtherCalls();
    }

    private static readonly AdviceContext TestAdvice = new(new ServiceCollection().BuildServiceProvider());

    private static Task Invoke(PushControlHandler handler, string policy, ClaimsPrincipal principal) => policy switch {
        PushPolicies.Create => handler.HandleAsync(new CreatePushControlRequest(principal, "", ""), TestAdvice),
        PushPolicies.List   => handler.HandleAsync(new ListPushControlRequest(principal), TestAdvice),
        PushPolicies.Delete => handler.HandleAsync(new DeletePushControlRequest(principal, null, Guid.Empty, Guid.Empty), TestAdvice),
        _                   => throw new ArgumentOutOfRangeException(nameof(policy)),
    };

    private static ClaimsPrincipal Principal() => new(new ClaimsIdentity([new Claim("sub", "owners/one")], "Test"));
}
