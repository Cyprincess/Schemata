using Schemata.Core.Building;
using System;
using System.Linq;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Caching.Skeleton;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Tests.Shared.Resources;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Resource.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using Xunit;

using Schemata.Abstractions.Advisors;
namespace Schemata.Resource.Foundation.Integration.Tests;

public class CommandHandlersShould
{
    [Fact]
    public async Task Standard_Create_Alias_And_Default_Reach_The_Resource_Mutation() {
        var services = new ServiceCollection();
        var registry = new ResourceRegistry();
        services.AddSingleton(registry);
        services.AddSingleton(Mock.Of<ICacheProvider>());
        services.AddResource(new ResourceAttribute<Entity, Request, Detail, Summary>(), registry);
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        services.AddSingleton(mapper.Object);
        var unit = AddCreate<Entity>(services, "entities/created", mapper);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var result = await dispatcher.SendAsync<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>(
            new(new() { Name = "created" }, null));
        var keyed = scope.ServiceProvider.GetRequiredKeyedService<IRequestHandler<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>>(ResourceConstants.Handlers.Default);
        var fallback = await keyed.HandleAsync(new(new() { Name = "created" }, null), new(scope.ServiceProvider));

        Assert.Equal("entities/created", result.Detail?.CanonicalName);
        Assert.Equal("entities/created", fallback.Detail?.CanonicalName);
        unit.Verify(u => u.CommitAsync(CancellationToken.None), Times.Exactly(2));
    }

    [Fact]
    public async Task Resources_Sharing_Dtos_Execute_Distinct_Standard_Handlers() {
        var services = new ServiceCollection();
        var registry = new ResourceRegistry();
        services.AddSingleton(registry);
        services.AddSingleton(Mock.Of<ICacheProvider>());
        services.AddResource(new ResourceAttribute<Entity, Request, Detail, Summary>(), registry);
        services.AddResource(new ResourceAttribute<SecondEntity, Request, Detail, Summary>(), registry);
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        services.AddSingleton(mapper.Object);
        var first = AddCreate<Entity>(services, "entities/one", mapper);
        var second = AddCreate<SecondEntity>(services, "second_entities/two", mapper);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        var one = await dispatcher.SendAsync<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>(new(new(), null));
        var two = await dispatcher.SendAsync<CreateResourceRequest<SecondEntity, Request, Detail>, CreateResultBase<Detail>>(new(new(), null));

        Assert.Equal("entities/one", one.Detail?.CanonicalName);
        Assert.Equal("second_entities/two", two.Detail?.CanonicalName);
        first.Verify(u => u.CommitAsync(CancellationToken.None), Times.Once);
        second.Verify(u => u.CommitAsync(CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task A_Direct_Custom_Handler_Runs_For_Its_Declared_Verb_And_Principal() {
        var services = new ServiceCollection();
        var registry = new ResourceRegistry();
        services.AddSingleton(registry);
        services.AddSingleton(Mock.Of<ICacheProvider>());
        services.AddResource(new ResourceAttribute<Entity, Request, Detail, Summary> {
            Methods = [new("run", typeof(RunHandler), ResourceMethodScope.Collection)],
        }, registry);
        services.AddSingleton(Mock.Of<IRepository<Entity>>(MockBehavior.Strict));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "caller")], "test"));

        var result = await dispatcher.SendAsync<ResourceMethodRequest<Entity, RunResourceRequest, Detail>, Detail>(new("run", null, new(), principal));

        Assert.Equal("entities/caller", result.CanonicalName);
    }

    [Fact]
    public async Task Built_In_Custom_Handlers_Address_The_Entity_That_Owns_The_Closure() {
        var services = new ServiceCollection();
        var registry = new ResourceRegistry();
        services.AddSingleton(registry);
        services.AddSingleton(Mock.Of<ICacheProvider>());
        services.AddResource(new ResourceAttribute<SoftEntity, Request, Detail, Summary>(), registry);
        services.AddResource(new ResourceAttribute<SecondSoftEntity, Request, Detail, Summary>(), registry);
        var first = AddExpunge(services, new SoftEntity { Name = "a", CanonicalName = "soft_entities/a", DeleteTime = new DateTime(2026, 1, 1) });
        var second = AddExpunge(services, new SecondSoftEntity { Name = "b", CanonicalName = "second_soft_entities/b", DeleteTime = new DateTime(2026, 1, 1) });
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        await dispatcher.SendAsync<ResourceMethodRequest<SoftEntity, ExpungeResourceRequest<SoftEntity>, EmptyResourceResponse>, EmptyResourceResponse>(new("expunge", "soft_entities/a", new(), null));
        await dispatcher.SendAsync<ResourceMethodRequest<SecondSoftEntity, ExpungeResourceRequest<SecondSoftEntity>, EmptyResourceResponse>, EmptyResourceResponse>(new("expunge", "second_soft_entities/b", new(), null));
        first.Verify(u => u.CommitAsync(CancellationToken.None), Times.Once);
        second.Verify(u => u.CommitAsync(CancellationToken.None), Times.Once);

        var firstPurge = await Assert.ThrowsAsync<FailedPreconditionException>(() => dispatcher
            .SendAsync<ResourceMethodRequest<SoftEntity, PurgeResourceRequest<SoftEntity>, Operation>, Operation>(new("purge", null, new() { Filter = "*" }, null)));
        var secondPurge = await Assert.ThrowsAsync<FailedPreconditionException>(() => dispatcher
            .SendAsync<ResourceMethodRequest<SecondSoftEntity, PurgeResourceRequest<SecondSoftEntity>, Operation>, Operation>(new("purge", null, new() { Filter = "*" }, null)));
        Assert.Equal("SCHEDULER", Assert.Single(Assert.Single(firstPurge.Details!.OfType<PreconditionFailureDetail>()).Violations!).Type);
        Assert.Equal("SCHEDULER", Assert.Single(Assert.Single(secondPurge.Details!.OfType<PreconditionFailureDetail>()).Violations!).Type);
    }

    private static Mock<IUnitOfWork> AddCreate<TEntity>(IServiceCollection services, string name, Mock<ISimpleMapper> mapper)
        where TEntity : class, ICanonicalName, new() {
        var unit = UnitOfWorkMock.Create();
        var repository = UnitOfWorkMock.Repository<TEntity>(unit);
        mapper.Setup(m => m.Map<Request, TEntity>(It.IsAny<Request>())).Returns(() => new TEntity { CanonicalName = name });
        mapper.Setup(m => m.Map<TEntity, Detail>(It.IsAny<TEntity>())).Returns((TEntity entity) => new Detail { CanonicalName = entity.CanonicalName });
        services.AddSingleton(repository.Object);
        var mutation = new Mock<IResourceMutation<TEntity>>(MockBehavior.Strict);
        mutation.Setup(m => m.GetIsolationLevel(Operations.Create)).Returns((System.Data.IsolationLevel?)null);
        mutation.Setup(m => m.CreateAsync(It.Is<TEntity>(candidate => candidate.CanonicalName == name), unit.Object, CancellationToken.None))
                .ReturnsAsync(MutationResult.Applied);
        services.AddSingleton(mutation.Object);
        return unit;
    }

    private static Mock<IUnitOfWork> AddExpunge<TEntity>(IServiceCollection services, TEntity row)
        where TEntity : class, ICanonicalName, ISoftDelete {
        var unit = UnitOfWorkMock.Create();
        var repository = UnitOfWorkMock.Repository<TEntity>(unit);
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<TEntity>, IQueryable<TEntity>>>(),
                    It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<TEntity>, IQueryable<TEntity>> query, CancellationToken _, QueryOptions _) =>
                      new ValueTask<TEntity?>(query(new[] { row }.AsQueryable()).SingleOrDefault()));
        services.AddSingleton(repository.Object);
        var owner = new Mock<IResourceMutation<TEntity>>(MockBehavior.Strict);
        owner.Setup(m => m.GetIsolationLevel(Operations.Expunge)).Returns((System.Data.IsolationLevel?)null);
        owner.Setup(m => m.DeleteAsync(row, unit.Object, Operations.Expunge, CancellationToken.None))
             .ReturnsAsync(MutationResult.Applied);
        services.AddSingleton(owner.Object);
        return unit;
    }

    [CanonicalName("entities/{entity}")]
    public sealed class Entity : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    [CanonicalName("second_entities/{second_entity}")]
    public sealed class SecondEntity : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    [CanonicalName("soft_entities/{soft_entity}")]
    public sealed class SoftEntity : ICanonicalName, ISoftDelete
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
        public DateTime? DeleteTime  { get; set; }
        public DateTime? PurgeTime   { get; set; }
    }

    [CanonicalName("second_soft_entities/{second_soft_entity}")]
    public sealed class SecondSoftEntity : ICanonicalName, ISoftDelete
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
        public DateTime? DeleteTime  { get; set; }
        public DateTime? PurgeTime   { get; set; }
    }

    public sealed class Request : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    public sealed class Detail : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed class Summary : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed class RunResourceRequest : ICommand<Detail>, IRequestPrincipal
    {
        public ClaimsPrincipal? Principal { get; set; }
    }

    private sealed class RunHandler : IRequestHandler<RunResourceRequest, Detail>
    {
        public Task<Detail> HandleAsync(RunResourceRequest request, AdviceContext context, CancellationToken ct = default) {
            return Task.FromResult(new Detail { CanonicalName = $"entities/{request.Principal?.Identity?.Name}" });
        }
    }
}
