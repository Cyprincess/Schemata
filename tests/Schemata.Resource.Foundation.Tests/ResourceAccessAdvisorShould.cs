using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Security.Skeleton;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Resource.Foundation.Tests;

public sealed class ResourceAccessAdvisorShould
{
    private static IPermissionResolver PermissionResolver() {
        var resolver = new Mock<IPermissionResolver>(MockBehavior.Strict);
        resolver.Setup(value => value.Resolve(It.IsAny<string>(), It.IsAny<Type>())).Returns("permission");
        return resolver.Object;
    }

    [Fact]
    public async Task Access_Advisors_Pass_The_Expected_Loaded_Entity_Request_Operation_And_Principal() {
        var entity    = new Entity { Name = "e1", CanonicalName = "entities/e1" };
        var request   = new Request { Name = "request" };
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var access    = new Mock<IAccessProvider<Entity, Request>>(MockBehavior.Strict);
        access.Setup(provider => provider.HasAccessAsync(entity,
                         It.Is<AccessContext<Request>>(context => context.Operation == nameof(Operations.Create) && ReferenceEquals(context.Request, request) && context.Stage == AccessStage.Instance && context.Name == entity.CanonicalName),
                         principal, It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Allowed);
        access.Setup(provider => provider.HasAccessAsync(entity,
                         It.Is<AccessContext<Request>>(context => context.Operation == nameof(Operations.Update) && ReferenceEquals(context.Request, request)),
                         principal, It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Allowed);
        var create = new ResourceCreateAccessAdvisor<Entity, Request, Detail>(access.Object, PermissionResolver());
        var update = new ResourceUpdateAccessAdvisor<Entity, Request, Detail>(access.Object, PermissionResolver());

        var createResult = await create.AdviseAsync(new(Mock.Of<IServiceProvider>()), request, entity, principal, new());
        var updateResult = await update.AdviseAsync(new(Mock.Of<IServiceProvider>()), request, entity, principal, new());

        Assert.Equal(AdviseResult.Continue, createResult);
        Assert.Equal(AdviseResult.Continue, updateResult);
        access.VerifyAll();
    }

    [Fact]
    public async Task Access_Advisors_Pass_Loaded_Entities_For_Get_And_Delete() {
        var entity    = new Entity { Name = "e1", CanonicalName = "entities/e1" };
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var get       = new GetRequest { Name = entity.CanonicalName };
        var delete    = new DeleteRequest { Name = entity.CanonicalName };
        var getAccess = new Mock<IAccessProvider<Entity, GetRequest>>(MockBehavior.Strict);
        var deleteAccess = new Mock<IAccessProvider<Entity, DeleteRequest>>(MockBehavior.Strict);
        getAccess.Setup(provider => provider.HasAccessAsync(entity,
                            It.Is<AccessContext<GetRequest>>(context => context.Operation == nameof(Operations.Get) && ReferenceEquals(context.Request, get)),
                            principal, It.IsAny<CancellationToken>()))
                 .ReturnsAsync(AccessDecision.Allowed);
        deleteAccess.Setup(provider => provider.HasAccessAsync(entity,
                               It.Is<AccessContext<DeleteRequest>>(context => context.Operation == nameof(Operations.Delete) && ReferenceEquals(context.Request, delete)),
                               principal, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(AccessDecision.Allowed);

        var getResult = await new ResourceGetAccessAdvisor<Entity, Detail>(getAccess.Object, PermissionResolver()).AdviseAsync(new(Mock.Of<IServiceProvider>()), get, entity, principal, new());
        var deleteResult = await new ResourceDeleteAccessAdvisor<Entity, Detail>(deleteAccess.Object, PermissionResolver()).AdviseAsync(new(Mock.Of<IServiceProvider>()), delete, entity, principal, new());

        Assert.Equal(AdviseResult.Continue, getResult);
        Assert.Equal(AdviseResult.Continue, deleteResult);
        getAccess.VerifyAll();
        deleteAccess.VerifyAll();
    }

    [Fact]
    public async Task List_Access_Has_No_Loaded_Entity_And_Entitlement_Filters_The_Container() {
        var request   = new ListRequest { Parent = "parents/one" };
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var access    = new Mock<IAccessProvider<Entity, ListRequest>>(MockBehavior.Strict);
        var entitlement = new Mock<IEntitlementProvider<Entity, ListRequest>>(MockBehavior.Strict);
        access.Setup(provider => provider.HasAccessAsync(null,
                         It.Is<AccessContext<ListRequest>>(context => context.Operation == nameof(Operations.List) && ReferenceEquals(context.Request, request)),
                         principal, It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Allowed);
        entitlement.Setup(provider => provider.GenerateEntitlementExpressionAsync(
                               It.Is<AccessContext<ListRequest>>(context => context.Operation == nameof(Operations.List) && ReferenceEquals(context.Request, request)),
                               principal, It.IsAny<CancellationToken>()))
                   .ReturnsAsync(entity => entity.Name == "allowed");
        var container = new ResourceRequestContainer<Entity>();

        var accessResult = await new ResourceListAccessAdvisor<Entity, Summary>(access.Object, PermissionResolver()).AdviseAsync(new(Mock.Of<IServiceProvider>()), request, container, principal, new());
        var entitlementResult = await new ResourceEntitlementListAdvisor<Entity, Summary>(entitlement.Object).AdviseAsync(new(Mock.Of<IServiceProvider>()), request, container, principal, new());
        var names = container.Query(new[] { new Entity { Name = "allowed" }, new Entity { Name = "denied" } }.AsQueryable()).Select(entity => entity.Name).ToArray();

        Assert.Equal(AdviseResult.Continue, accessResult);
        Assert.Equal(AdviseResult.Continue, entitlementResult);
        Assert.Equal(new[] { "allowed" }, names);
        access.VerifyAll();
        entitlement.VerifyAll();
    }

    [Fact]
    public async Task Method_Access_Uses_The_Context_Verb_And_Loaded_Entity() {
        var entity    = new Entity { Name = "e1", CanonicalName = "entities/e1" };
        var request   = new MethodRequest();
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var access    = new Mock<IAccessProvider<Entity, MethodRequest>>(MockBehavior.Strict);
        access.Setup(provider => provider.HasAccessAsync(entity,
                         It.Is<AccessContext<MethodRequest>>(context => context.Operation == "archive" && ReferenceEquals(context.Request, request)),
                         principal, It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Allowed);
        var context = new AdviceContext(Mock.Of<IServiceProvider>());
        var execution = new ResourceMethodExecution<Entity, MethodRequest, MethodResponse> {
            Verb      = "archive",
            Request   = request,
            Principal = principal,
            Entity    = entity,
        };

        var result = await new ResourceMethodAccessAdvisor<Entity, MethodRequest, MethodResponse>(access.Object, PermissionResolver()).AdviseAsync(context, execution);

        Assert.Equal(AdviseResult.Continue, result);
        access.VerifyAll();
    }
    [Fact]
    public async Task Create_Access_Denial_Uses_The_Mapped_Entity_And_Reports_Permission_Denied_Without_A_Get_Probe() {
        var entity = new Entity { Name = "created", CanonicalName = "entities/created" };
        var request = new Request { Name = "created" };
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var access = new Mock<IAccessProvider<Entity, Request>>(MockBehavior.Strict);
        access.Setup(provider => provider.HasAccessAsync(entity, It.IsAny<AccessContext<Request>>(), principal, It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Denied);

        var exception = await Assert.ThrowsAsync<PermissionDeniedException>(() => new ResourceCreateAccessAdvisor<Entity, Request, Detail>(access.Object, PermissionResolver()).AdviseAsync(new(Mock.Of<IServiceProvider>()), request, entity, principal, new()));

        Assert.Equal(403, exception.Code);
        Assert.Equal("PERMISSION_DENIED", exception.Status);
        Assert.Equal(ErrorReasons.InsufficientPermission, Assert.Single(exception.Details!.OfType<ErrorInfoDetail>()).Reason);
        access.Verify(provider => provider.HasAccessAsync(entity, It.Is<AccessContext<Request>>(context => context.Operation == nameof(Operations.Create) && ReferenceEquals(context.Request, request) && context.Stage == AccessStage.Instance && context.Name == entity.CanonicalName), principal, It.IsAny<CancellationToken>()), Times.Once);
        access.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Update_Access_Denial_Reports_Permission_Denied_Even_When_A_Read_Would_Also_Fail() {
        var entity = new Entity { Name = "e1", CanonicalName = "entities/e1" };
        var request = new Request { Name = "e1" };
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var access = new Mock<IAccessProvider<Entity, Request>>(MockBehavior.Strict);
        access.Setup(provider => provider.HasAccessAsync(entity, It.IsAny<AccessContext<Request>>(), principal, It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Denied);

        var exception = await Assert.ThrowsAsync<PermissionDeniedException>(() => new ResourceUpdateAccessAdvisor<Entity, Request, Detail>(access.Object, PermissionResolver()).AdviseAsync(new(Mock.Of<IServiceProvider>()), request, entity, principal, new()));

        Assert.Equal(403, exception.Code);
        Assert.Equal("PERMISSION_DENIED", exception.Status);
        Assert.Equal(ErrorReasons.InsufficientPermission, Assert.Single(exception.Details!.OfType<ErrorInfoDetail>()).Reason);
        access.Verify(provider => provider.HasAccessAsync(entity, It.Is<AccessContext<Request>>(context => context.Operation == nameof(Operations.Update) && ReferenceEquals(context.Request, request)), principal, It.IsAny<CancellationToken>()), Times.Once);
        access.VerifyNoOtherCalls();
    }



    public sealed class Entity : ICanonicalName
    {
        public string? Name { get; set; }

        public string? CanonicalName { get; set; }
    }

    public sealed class Request : ICanonicalName
    {
        public string? Name { get; set; }

        public string? CanonicalName { get; set; }
    }
    public sealed class MethodRequest : IRequest<MethodResponse>, IRequestPrincipal
    {
        public ClaimsPrincipal? Principal { get; set; }
    }

    public sealed class MethodResponse : ICanonicalName
    {
        public string? Name { get; set; }

        public string? CanonicalName { get; set; }
    }


    public sealed class Detail : ICanonicalName
    {
        public string? Name { get; set; }

        public string? CanonicalName { get; set; }
    }

    private sealed class Summary : ICanonicalName
    {
        public string? Name { get; set; }

        public string? CanonicalName { get; set; }
    }
}
