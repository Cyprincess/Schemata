using Schemata.Core.Building;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Resource.Foundation;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Resource.Tests.Fixtures;
using Xunit;

namespace Schemata.Resource.Tests;

public class ResourceDetailResponsePipelineAdvisorShould
{
    private static readonly Guid Timestamp = Guid.Parse("0f8fad5b-d9cb-469f-a666-085b969149fb");

    private static string WeakTag(Guid timestamp) {
        return $"W/\"{
            Convert.ToBase64String(timestamp.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        }\"";
    }

    [Fact]
    public async Task Create_Dispatch_DerivesParent_And_SetsWeakETag() {
        var detail = MappedDetail();

        using var services = BuildServices<Detail>(CreateRepository(), CreateMapper(detail));
        var result = await DispatchCreateAsync(services);

        Assert.NotNull(result.Detail);
        Assert.Equal("organizations/o/projects/p", result.Detail.Parent);
        Assert.Equal(WeakTag(Timestamp), result.Detail.EntityTag);
    }

    [Fact]
    public async Task Get_Dispatch_DerivesParent_And_SetsWeakETag() {
        var detail = MappedDetail();
        detail.Parent = "stale/parent";

        using var services = BuildServices<Detail>(CreateRepository(), CreateMapper(detail));
        var result = await DispatchGetAsync<Detail>(services);

        // Derivation overrides whatever the mapping left behind.
        Assert.NotNull(result.Detail);
        Assert.Equal("organizations/o/projects/p", result.Detail.Parent);
        Assert.Equal(WeakTag(Timestamp), result.Detail.EntityTag);
    }

    [Fact]
    public async Task Update_Dispatch_DerivesParent_And_SetsWeakETag() {
        var detail = MappedDetail();

        using var services = BuildServices<Detail>(CreateRepository(), CreateMapper(detail));
        var result = await DispatchUpdateAsync(services);

        Assert.NotNull(result.Detail);
        Assert.Equal("organizations/o/projects/p", result.Detail.Parent);
        Assert.Equal(WeakTag(Timestamp), result.Detail.EntityTag);
    }

    [Fact]
    public async Task Get_EmptyTimestamp_LeavesEntityTag_Unset() {
        var detail = MappedDetail();
        detail.Timestamp = Guid.Empty;

        using var services = BuildServices<Detail>(CreateRepository(Guid.Empty), CreateMapper(detail));
        var result = await DispatchGetAsync<Detail>(services);

        Assert.NotNull(result.Detail);
        Assert.Equal("organizations/o/projects/p", result.Detail.Parent);
        Assert.Null(result.Detail.EntityTag);
    }

    [Fact]
    public async Task Get_CustomEntityTagProvider_OverridesDefaultTag() {
        var detail = MappedDetail();

        using var services = BuildServices<Detail>(CreateRepository(), CreateMapper(detail), services => {
            services.AddSingleton<IEntityTagProvider>(new FixedEntityTagProvider("W/\"custom\""));
        });
        var result = await DispatchGetAsync<Detail>(services);

        Assert.NotNull(result.Detail);
        Assert.Equal("organizations/o/projects/p", result.Detail.Parent);
        Assert.Equal("W/\"custom\"", result.Detail.EntityTag);
    }

    [Fact]
    public async Task Get_PlainDetail_ReturnsContinuationDetail() {
        var detail = new PlainDetail { CanonicalName = "organizations/o/projects/p/datasets/d" };

        using var services = BuildServices<PlainDetail>(CreateRepository(), CreatePlainMapper(detail));
        var result = await DispatchGetAsync<PlainDetail>(services);

        Assert.Same(detail, result.Detail);
    }

    [Fact]
    public async Task Get_NullDetail_ReturnsContinuationResponse() {
        var advisor  = new ResourceGetResponsePipelineAdvisor<Entity, Detail>();
        var ctx      = new AdviceContext(BuildTagServices());
        var response = new GetResultBase<Detail> { Detail = null };
        var calls    = 0;

        var result = await advisor.AdviseAsync(
            ctx, new(new(), null), _ => {
                calls++;
                return Task.FromResult(response);
            }, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Same(response, result);
        Assert.Null(result.Detail);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("organizations/o/projects/p/datasets/d", "organizations/o/projects/p")]
    public async Task DerivedParent_MatchesDeclaredPattern(string? canonical, string? expected) {
        var detail = new Detail { CanonicalName = canonical };

        var advisor  = new ResourceGetResponsePipelineAdvisor<Entity, Detail>();
        var ctx      = new AdviceContext(BuildTagServices());
        var response = new GetResultBase<Detail> { Detail = detail };

        await advisor.AdviseAsync(ctx, new(new(), null), _ => Task.FromResult(response), CancellationToken.None);

        Assert.Equal(expected, detail.Parent);
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("organizations/o/projects/p/datasets/d", "organizations/o/projects/p")]
    [InlineData("companies/c/divisions/d/records/r", "companies/c/divisions/d")]
    [InlineData("accounts/a", null)]
    public async Task Method_Response_Uses_Returned_Resource_Identity(string canonical, string? parent) {
        using var provider = MethodResponseServices();
        var response = new Detail { CanonicalName = canonical, Parent = "stale/parent" };
        var advisor = new ResourceMethodResponsePipelineAdvisor<Entity, MethodRequest, Detail>();

        var result = await advisor.AdviseAsync(new(provider),
            new("inspect", "organizations/other/projects/other/datasets/other", new(), null),
            _ => Task.FromResult(response), CancellationToken.None);

        Assert.Equal(canonical, result.CanonicalName);
        Assert.Equal(parent, result.Parent);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Method_Response_Rejects_An_Unpaired_Prefix_Without_Repeating_The_Handler() {
        using var provider = MethodResponseServices();
        var advisor = new ResourceMethodResponsePipelineAdvisor<Entity, MethodRequest, Detail>();
        var calls = 0;

        await Assert.ThrowsAsync<InvalidArgumentException>(() => advisor.AdviseAsync(new(provider),
            new("inspect", "organizations/o/projects/p/datasets/d", new(), null),
            _ => {
                calls++;
                return Task.FromResult(new Detail { CanonicalName = "unpaired/companies/c/divisions/d/records/r" });
            }, CancellationToken.None));

        Assert.Equal(1, calls);
    }

    private static ServiceProvider MethodResponseServices() {
        var registry = new ResourceRegistry();
        registry.Add(new ResourceAttribute<Entity, Request, Detail, Summary>(), []);
        registry.Add(new ResourceAttribute<ForeignEntity, Request, Detail, Summary>(), []);
        registry.Add(new ResourceAttribute<RootEntity, Request, Detail, Summary>(), []);
        return new ServiceCollection().AddSingleton<IResourceTypeResolver>(new DefaultResourceTypeResolver(registry)).BuildServiceProvider();
    }

    [CanonicalName("companies/{company}/divisions/{division}/records/{record}")]
    public sealed class ForeignEntity : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    [CanonicalName("accounts/{account}")]
    public sealed class RootEntity : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed class MethodRequest : IRequest<Detail>;

    [Fact]
    public async Task Delete_Dispatch_Shapes_The_Overridden_Handler_Detail_Once() {
        var detail = MappedDetail();
        var handler = new Mock<IRequestHandler<DeleteResourceRequest<Entity, Detail>, DeleteResultBase<Detail>>>(MockBehavior.Strict);
        handler.Setup(h => h.HandleAsync(
                    It.Is<DeleteResourceRequest<Entity, Detail>>(request => request.Name == "organizations/o/projects/p/datasets/d"),
                    It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(new DeleteResultBase<Detail> { Detail = detail });
        using var services = BuildServices<Detail>(CreateRepository(), CreateMapper(detail), s => s.AddSingleton(handler.Object));
        using var scope = services.CreateScope();

        var result = await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
            .SendAsync<DeleteResourceRequest<Entity, Detail>, DeleteResultBase<Detail>>(
                new("organizations/o/projects/p/datasets/d", null, null));

        Assert.NotNull(result.Detail);
        Assert.Equal("organizations/o/projects/p/datasets/d", result.Detail.CanonicalName);
        Assert.Equal("organizations/o/projects/p", result.Detail.Parent);
        Assert.Equal("W/\"W62PD8vZn0amZghblpFJ-w\"", result.Detail.EntityTag);
        handler.Verify(h => h.HandleAsync(
            It.IsAny<DeleteResourceRequest<Entity, Detail>>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    #region Dispatch helpers

    private static Task<CreateResultBase<Detail>> DispatchCreateAsync(ServiceProvider services) {
        var dispatcher = new InProcessRequestDispatcher(services);
        return dispatcher.SendAsync<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>(
            new(new(), null), CancellationToken.None);
    }

    private static Task<GetResultBase<TGetDetail>> DispatchGetAsync<TGetDetail>(ServiceProvider services)
        where TGetDetail : class, ICanonicalName {
        var dispatcher = new InProcessRequestDispatcher(services);
        return dispatcher.SendAsync<GetResourceQueryRequest<Entity, TGetDetail>, GetResultBase<TGetDetail>>(
            new(new() { CanonicalName = "organizations/o/projects/p/datasets/e1" }, null), CancellationToken.None);
    }

    private static Task<UpdateResultBase<Detail>> DispatchUpdateAsync(ServiceProvider services) {
        var dispatcher = new InProcessRequestDispatcher(services);
        return dispatcher.SendAsync<UpdateResourceRequest<Entity, Request, Detail>, UpdateResultBase<Detail>>(
            new("organizations/o/projects/p/datasets/e1", new(), null), CancellationToken.None);
    }

    private static Detail MappedDetail() {
        return new() {
            CanonicalName = "organizations/o/projects/p/datasets/d",
            Timestamp     = Timestamp,
        };
    }

    private static Mock<IRepository<Entity>> CreateRepository(Guid? timestamp = null) {
        var repository = new Mock<IRepository<Entity>>();
        repository.Setup(r => r.Begin()).Returns(() => UnitOfWorkMock.Create().Object);
        repository.Setup(r => r.SingleOrDefaultAsync(
                          It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                          It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<Entity?>(new Entity {
                      Name = "e1", CanonicalName = "organizations/o/projects/p/datasets/e1", Timestamp = timestamp ?? Timestamp,
                  }));

        return repository;
    }

    private static Mock<ISimpleMapper> CreateMapper(Detail detail) {
        var mapper = new Mock<ISimpleMapper>();
        mapper.Setup(m => m.Map<Request, Entity>(It.IsAny<Request>()))
              .Returns(new Entity { Name = "e1", CanonicalName = "organizations/o/projects/p/datasets/e1" });
        mapper.Setup(m => m.Map<Entity, Detail>(It.IsAny<Entity>()))
              .Returns(detail);

        return mapper;
    }

    private static Mock<ISimpleMapper> CreatePlainMapper(PlainDetail detail) {
        var mapper = new Mock<ISimpleMapper>();
        mapper.Setup(m => m.Map<Entity, PlainDetail>(It.IsAny<Entity>()))
              .Returns(detail);

        return mapper;
    }

    private static ServiceProvider BuildTagServices() {
        var services = new ServiceCollection();
        services.AddSingleton<IEntityTagProvider, DefaultEntityTagProvider>();

        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildServices<TDetailView>(
        Mock<IRepository<Entity>>  repository,
        Mock<ISimpleMapper>        mapper,
        Action<ServiceCollection>? configure = null
    )
        where TDetailView : class, ICanonicalName {
        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        services.AddSingleton(mapper.Object);
        services.AddSingleton(ResourceMutationMock.Create<Entity>().Object);
        configure?.Invoke(services);
        var registry = new ResourceRegistry();
        services.AddSingleton(registry);
        services.AddResource(new ResourceAttribute<Entity, Request, TDetailView, Summary>(), registry);

        return services.BuildServiceProvider();
    }

    #endregion

    private sealed class FixedEntityTagProvider(string tag) : IEntityTagProvider
    {
        #region IEntityTagProvider Members

        public string? GetEntityTag<TEntity, TDetail>(TDetail? detail, AdviceContext ctx)
            where TEntity : class, ICanonicalName
            where TDetail : class, ICanonicalName {
            return tag;
        }

        #endregion
    }

    #region Fixtures

    [CanonicalName("organizations/{organization}/projects/{project}/datasets/{dataset}")]
    public sealed class Entity : ICanonicalName, IConcurrency
    {
        public Guid Timestamp { get; set; }
        public string? Organization  { get; set; }
        public string? Project       { get; set; }
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    public sealed class Request : ICanonicalName
    {
        public string? DisplayName { get; set; }

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    public sealed class Detail : ICanonicalName, IChild, IFreshness, IConcurrency
    {
        public string? Parent { get; set; }

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }

        public string? EntityTag { get; set; }

        public Guid Timestamp { get; set; }
    }

    public sealed class PlainDetail : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    public sealed class Summary : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    #endregion
}
