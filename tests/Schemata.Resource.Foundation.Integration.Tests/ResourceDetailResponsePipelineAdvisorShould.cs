using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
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

    [Theory]
    [InlineData("default", false, "W/\"organizations/o/projects/p\"")]
    [InlineData("replacement", false, "W/\"organizations/o/projects/p\"")]
    [InlineData("handled", false, "W/\"organizations/o/projects/p\"")]
    [InlineData("replacement", true, null)]
    [InlineData("handled", true, null)]
    [InlineData("bypassed", false, null)]
    public async Task Update_Shapes_Live_And_Preview_Results_Unless_The_Host_Bypasses_The_Handler(
        string path, bool validateOnly, string? tag
    ) {
        var detail = MappedDetail();
        detail.Parent = "stale/parent";
        using var services = BuildServices<Detail>(CreateRepository(), CreateMapper(detail), services => {
            services.AddSingleton<IEntityTagProvider, ParentTagProvider>();
            if (path == "replacement") {
                services.AddSingleton<IRequestHandler<UpdateResourceRequest<Entity, Request, Detail>, UpdateResultBase<Detail>>>(
                    new ReplacementUpdate(detail));
            } else if (path == "handled") {
                services.AddSingleton<IResourceUpdateAdvisor<Entity, Request, Detail>>(new HandledUpdate(detail));
            } else if (path == "bypassed") {
                services.AddSingleton<
                    IRequestPipelineAdvisor<UpdateResourceRequest<Entity, Request, Detail>, UpdateResultBase<Detail>>>(
                    new BypassedUpdate(detail));
            }
        });

        var result = await DispatchUpdateAsync(services, validateOnly);

        Assert.NotNull(result.Detail);
        Assert.Equal(path == "bypassed" ? "stale/parent" : "organizations/o/projects/p", result.Detail.Parent);
        Assert.Equal(tag, result.Detail.EntityTag);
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
        var dispatcher = services.GetRequiredService<IRequestDispatcher>();
        return dispatcher.SendAsync<CreateResourceRequest<Entity, Request, Detail>, CreateResultBase<Detail>>(
            new(new(), null), CancellationToken.None);
    }

    private static Task<GetResultBase<TGetDetail>> DispatchGetAsync<TGetDetail>(ServiceProvider services)
        where TGetDetail : class, ICanonicalName {
        var dispatcher = services.GetRequiredService<IRequestDispatcher>();
        return dispatcher.SendAsync<GetResourceQueryRequest<Entity, TGetDetail>, GetResultBase<TGetDetail>>(
            new(new() { CanonicalName = "organizations/o/projects/p/datasets/e1" }, null), CancellationToken.None);
    }

    private static Task<UpdateResultBase<Detail>> DispatchUpdateAsync(ServiceProvider services, bool validateOnly = false) {
        var dispatcher = services.GetRequiredService<IRequestDispatcher>();
        return dispatcher.SendAsync<UpdateResourceRequest<Entity, Request, Detail>, UpdateResultBase<Detail>>(
            new("organizations/o/projects/p/datasets/e1", new() { ValidateOnly = validateOnly }, null), CancellationToken.None);
    }

    private static Detail MappedDetail() {
        return new() {
            CanonicalName = "organizations/o/projects/p/datasets/d",
            Timestamp     = Timestamp,
        };
    }

    private static Mock<IRepository<Entity>> CreateRepository(Guid? timestamp = null) {
        var repository = new Mock<IRepository<Entity>>();
        var transaction = new Mock<IUnitOfWork>();
        transaction.Setup(t => t.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        repository.Setup(r => r.Begin()).Returns(transaction.Object);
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

    private static ServiceProvider BuildServices<TDetailView>(
        Mock<IRepository<Entity>>  repository,
        Mock<ISimpleMapper>        mapper,
        Action<ServiceCollection>? configure = null
    )
        where TDetailView : class, ICanonicalName {
        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddSingleton(repository.Object);
        services.AddSingleton(mapper.Object);
        var mutation = new Mock<IResourceMutation<Entity>>();
        mutation.Setup(m => m.CreateAsync(It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.Applied);
        mutation.Setup(m => m.UpdateAsync(
                    It.IsAny<Entity>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.Applied);
        services.AddSingleton(mutation.Object);
        configure?.Invoke(services);
        var options = new SchemataOptions();
        ResourceRegistry.GetOrAdd(options, services).Add(new ResourceAttribute<Entity, Request, TDetailView, Summary>(), []);
        services.AddSchemataResources(options);

        return services.BuildServiceProvider();
    }

    #endregion

    private sealed class ParentTagProvider : IEntityTagProvider
    {
        public string? GetEntityTag<TEntity, TDetail>(TDetail? detail, AdviceContext ctx)
            where TEntity : class, ICanonicalName
            where TDetail : class, ICanonicalName =>
            detail is IChild { Parent: { } parent } ? $"W/\"{parent}\"" : null;
    }

    private sealed class ReplacementUpdate(Detail detail)
        : IRequestHandler<UpdateResourceRequest<Entity, Request, Detail>, UpdateResultBase<Detail>>
    {
        public Task<UpdateResultBase<Detail>> HandleAsync(UpdateResourceRequest<Entity, Request, Detail> request,
            AdviceContext context, CancellationToken ct = default) => Task.FromResult(new UpdateResultBase<Detail> { Detail = detail });
    }

    private sealed class HandledUpdate(Detail detail) : IResourceUpdateAdvisor<Entity, Request, Detail>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, Request request, Entity entity, ClaimsPrincipal? principal,
            HandledResponse<UpdateResultBase<Detail>> handled, CancellationToken ct = default) {
            handled.SetResponse(new() { Detail = detail });
            return Task.FromResult(AdviseResult.Handle);
        }
    }

    private sealed class BypassedUpdate(Detail detail)
        : IRequestPipelineAdvisor<UpdateResourceRequest<Entity, Request, Detail>, UpdateResultBase<Detail>>
    {
        public int Order => 0;
        public Task<UpdateResultBase<Detail>> AdviseAsync(AdviceContext ctx, UpdateResourceRequest<Entity, Request, Detail> request,
            RequestHandlerContinuation<UpdateResultBase<Detail>> next, CancellationToken ct) =>
            Task.FromResult(new UpdateResultBase<Detail> { Detail = detail });
    }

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

    public sealed class Request : ICanonicalName, IValidation
    {
        public string? DisplayName { get; set; }
        public bool ValidateOnly { get; set; }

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
