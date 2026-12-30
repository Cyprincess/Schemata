using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using static Schemata.Abstractions.SchemataConstants;
using Schemata.Core;
using Schemata.Common;
using Schemata.Dispatch.Advisors;
using Schemata.Dispatch;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Core.Building;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Security.Skeleton.Advisors;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

public sealed class ResourceAuthorizationRegistrationShould
{
    [Theory]
    [InlineData("authorization-only")]
    [InlineData("combined-before")]
    [InlineData("combined-after")]
    [InlineData("repeated")]
    public async Task Create_Enforces_Activated_Security_And_Executes_Only_Once(string activation) {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        var builder = new SchemataResourceBuilder(options, services);
        if (activation == "combined-after") builder.Use<Entity, Request, Detail, Summary>();
        if (activation != "authorization-only") builder.WithAuthentication();
        builder.WithAuthorization();
        if (activation == "repeated") builder.WithAuthentication().WithAuthorization();
        if (activation != "combined-after") builder.Use<Entity, Request, Detail, Summary>();
        var (resolver, matcher) = Security(services);
        var handler = new Mock<IRequestHandler<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>>(MockBehavior.Strict);
        handler.Setup(h => h.HandleAsync(It.IsAny<CreateResourceRequest<Entity, Request, Detail>>(),
                       It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(new CreateResultBase<Detail> { Detail = new() { CanonicalName = "entities/created" } });
        services.AddSingleton(handler.Object);
        services.AddSchemataResources(options);
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        Task<CreateResultBase<Detail>> Create(ClaimsPrincipal? principal) => dispatcher
            .SendAsync<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>(new(new(), principal));
        if (activation == "authorization-only") {
            await Assert.ThrowsAsync<PermissionDeniedException>(() => Create(null));
            resolver.Verify(r => r.Resolve(nameof(Operations.Create), typeof(Entity)), Times.Once);
        } else {
            await Assert.ThrowsAsync<UnauthenticatedException>(() => Create(null));
            resolver.VerifyNoOtherCalls();
        }
        handler.VerifyNoOtherCalls();
        resolver.Invocations.Clear();
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));
        matcher.Setup(m => m.IsMatch(principal, "permission")).Returns(true);

        var result = await Create(principal);

        Assert.Equal("entities/created", result.Detail?.CanonicalName);
        handler.Verify(h => h.HandleAsync(It.IsAny<CreateResourceRequest<Entity, Request, Detail>>(),
            It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Once);
        resolver.Verify(r => r.Resolve(nameof(Operations.Create), typeof(Entity)), Times.Once);
        matcher.Verify(m => m.IsMatch(principal, "permission"), Times.Once);
    }

    [Fact]
    public async Task Authorization_Uses_The_Operation_And_Actual_Target_For_Each_Envelope() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        var builder = new SchemataResourceBuilder(options, services);
        builder.WithAuthorization();
        builder.Use<Entity, Request, Detail, Summary>(null, resource => resource.Methods = [new("archive", typeof(MethodHandler))]);
        services.AddSchemataResources(options);
        var (resolver, matcher) = Security(services);
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        await Denied<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>(new(new(), null), "Create");
        await Denied<UpdateResourceRequest<Entity, Request, Detail>, UpdateResultBase<Detail>>(new("entities/e1", new(), null), "Update", "entities/e1");
        await Denied<GetResourceQueryRequest<Entity, Detail>, GetResultBase<Detail>>(new(new(), null), "Get");
        await Denied<ListResourceQueryRequest<Entity, Summary>, ListResultBase<Entity, Summary>>(new(new(), null), "List");
        await Denied<DeleteResourceRequest<Entity, Detail>, DeleteResultBase<Detail>>(new("entities/e1", null, null), "Delete", "entities/e1");
        var caller = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var payload = new MethodRequest { Principal = new(new ClaimsIdentity("payload")) };
        matcher.Setup(m => m.IsMatch(caller, "permission")).Returns(false);
        await Denied<ResourceMethodRequest<Entity, MethodRequest, MethodResponse>, MethodResponse>(new("archive", "entities/e1", payload, caller), "archive", "entities/e1");
        matcher.Verify(m => m.IsMatch(caller, "permission"), Times.Once);
        await Denied<GetResourceQueryRequest<Entity, Detail>, GetResultBase<Detail>>(new(new() { CanonicalName = "entities/e1" }, null), "Get", "entities/e1");
        await Denied<GetResourceQueryRequest<Entity, Detail>, GetResultBase<Detail>>(new(new() { Name = "entities/e2" }, null), "Get", "entities/e2");

        async Task Denied<TRequest, TResponse>(TRequest request, string operation, string? name = null)
            where TRequest : class, IRequest<TResponse>, IRequestPrincipal
            where TResponse : class {
            resolver.Invocations.Clear();
            var error = await Assert.ThrowsAsync<PermissionDeniedException>(() => dispatcher.SendAsync<TRequest, TResponse>(request));
            resolver.Verify(r => r.Resolve(operation, typeof(Entity)), Times.Once);
            resolver.VerifyNoOtherCalls();
            if (name is not null) Assert.Equal(name, Assert.Single(error.Details!.OfType<ResourceInfoDetail>()).ResourceName);
        }
    }

    [Fact]
    public async Task Authorization_Uses_The_Application_Resolver_For_An_Already_Configured_Envelope() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        services.AddScoped<Func<CreateResourceRequest<Entity, Request, Detail>, ResourceTarget>>(_ => _ =>
            ResourceTarget.Instance("first", typeof(AnonymousEntity), "entities/override"));
        var builder = new SchemataResourceBuilder(options, services);
        builder.WithAuthorization();
        builder.Use<Entity, Request, Detail, Summary>();
        services.AddSchemataResources(options);
        var (resolver, _) = Security(services);
        using var root = services.BuildServiceProvider();
        using var scope = root.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var error = await Assert.ThrowsAsync<PermissionDeniedException>(() => dispatcher
            .SendAsync<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>(new(new(), null)));

        Assert.Equal("entities/override", Assert.Single(error.Details!.OfType<ResourceInfoDetail>()).ResourceName);
        resolver.Verify(r => r.Resolve("first", typeof(AnonymousEntity)), Times.Once);
        resolver.VerifyNoOtherCalls();
    }

    private static (Mock<IPermissionResolver>, Mock<IPermissionMatcher>) Security(IServiceCollection services) {
        var resolver = new Mock<IPermissionResolver>(MockBehavior.Strict);
        resolver.Setup(r => r.Resolve(It.IsAny<string>(), It.IsAny<Type>())).Returns("permission");
        var matcher = new Mock<IPermissionMatcher>(MockBehavior.Strict);
        services.AddSingleton(resolver.Object);
        services.AddSingleton(matcher.Object);
        return (resolver, matcher);
    }

    [Fact]
    public async Task Anonymous_List_Bypasses_Wrap_And_Instance_Access_But_Applies_Entitlement() {
        var services = new ServiceCollection();
        var options = new SchemataOptions();
        var request = new ListRequest();
        var access = new Mock<IAccessProvider<AnonymousEntity, ListRequest>>(MockBehavior.Strict);
        var entitlement = new Mock<IEntitlementProvider<AnonymousEntity, ListRequest>>(MockBehavior.Strict);
        var resolver = new Mock<IPermissionResolver>(MockBehavior.Strict);
        var matcher = new Mock<IPermissionMatcher>(MockBehavior.Strict);
        entitlement.Setup(provider => provider.GenerateEntitlementExpressionAsync(
                               It.Is<AccessContext<ListRequest>>(context => context.Operation == nameof(Operations.List) && ReferenceEquals(context.Request, request)),
                               null, It.IsAny<CancellationToken>()))
                   .ReturnsAsync(entity => entity.Name == "allowed");
        services.AddSingleton(access.Object);
        services.AddSingleton(entitlement.Object);
        services.AddSingleton(resolver.Object);
        services.AddSingleton(matcher.Object);
        var builder = new SchemataResourceBuilder(options, services);
        builder.WithAuthentication().WithAuthorization();
        builder.Use<AnonymousEntity, Request, Detail, Summary>();
        services.AddSchemataResources(options);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var envelope = new ListResourceQueryRequest<AnonymousEntity, Summary>(request, null);
        var context = new AdviceContext(scope.ServiceProvider);
        var advisors = scope.ServiceProvider.GetServices<IRequestPipelineAdvisor<ListResourceQueryRequest<AnonymousEntity, Summary>, ListResultBase<AnonymousEntity, Summary>>>().ToArray();
        var authentication = Assert.Single(advisors.OfType<AuthenticationPipelineAdvisor<ListResourceQueryRequest<AnonymousEntity, Summary>, ListResultBase<AnonymousEntity, Summary>>>());
        var authorization = Assert.Single(advisors.OfType<AuthorizationPipelineAdvisor<ListResourceQueryRequest<AnonymousEntity, Summary>, ListResultBase<AnonymousEntity, Summary>>>());
        var listAdvisors = scope.ServiceProvider.GetServices<IResourceListRequestAdvisor<AnonymousEntity, Summary>>().OrderBy(advisor => advisor.Order).ToArray();
        var container = new ResourceRequestContainer<AnonymousEntity>();
        var calls = 0;

        var result = await authentication.AdviseAsync(context, envelope,
            ct => authorization.AdviseAsync(context, envelope, async token => {
                calls++;
                foreach (var advisor in listAdvisors) {
                    var advice = await advisor.AdviseAsync(context, request, container, null, new(), token);
                    Assert.Equal(AdviseResult.Continue, advice);
                }

                return new();
            }, ct), CancellationToken.None);
        var names = container.Query(new[] { new AnonymousEntity { Name = "allowed" }, new AnonymousEntity { Name = "denied" } }.AsQueryable()).Select(entity => entity.Name).ToArray();

        Assert.NotNull(result);
        Assert.Equal(1, calls);
        Assert.Equal(new[] { "allowed" }, names);
        access.VerifyNoOtherCalls();
        entitlement.VerifyAll();
        resolver.VerifyNoOtherCalls();
        matcher.VerifyNoOtherCalls();
    }

    [CanonicalName("entities/{entity}")]
    [Anonymous(Operations.List)]
    public sealed class AnonymousEntity : ICanonicalName
    {
        public string? Name { get; set; }

        public string? CanonicalName { get; set; }
    }
    [CanonicalName("entities/{entity}")]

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

    public sealed class MethodHandler : IRequestHandler<MethodRequest, MethodResponse>
    {
        public Task<MethodResponse> HandleAsync(MethodRequest request, AdviceContext context, CancellationToken ct = default) {
            return Task.FromResult(new MethodResponse());
        }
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
