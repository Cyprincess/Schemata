using Schemata.Core.Building;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Schemata.Abstractions.Exceptions;
using Schemata.Resource.Foundation.Models;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Expressions.Skeleton;
using Schemata.Mapping.Skeleton;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Advisors;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Resource.Foundation;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Resource.Foundation.Handlers;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Resource.Tests;

public class ResourceListResponsePipelineAdvisorShould
{
    private const string TenantId = "t1";
    private const string Parent = "tenants/" + TenantId;

    [Fact]
    public async Task List_PopulatedResult_DerivesParent_OnResponseSummaries() {
        var rows = new[] {
            new Entity { Name = "e1", CanonicalName = "tenants/t1/hosts/e1" },
            new Entity { Name = "e2", CanonicalName = "tenants/t1/hosts/e2" },
            new Entity { Name = "e3", CanonicalName = "tenants/t1/hosts/e3" },
        };
        var canonicals = new Dictionary<string, string?> {
            ["e1"] = "tenants/t1/hosts/h1",
            ["e2"] = "tenants/t2/hosts/h2",
            ["e3"] = null,
        };

        var mapped = new List<Summary>();
        var (repository, mapper) = CreateDoubles(rows);
        mapper.Setup(m => m.Map<Entity, Summary>(It.IsAny<Entity>()))
              .Returns((Entity e) => {
                   var summary = new Summary { CanonicalName = canonicals[e.Name!] };
                   mapped.Add(summary);
                   return summary;
               });

        using var services = BuildServices<Summary>(repository.Object, mapper.Object);
        var dispatcher = new InProcessRequestDispatcher(services);

        var result = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, Summary>, ListResultBase<Entity, Summary>>(
            new(new() { Parent = Parent }, null), CancellationToken.None);

        Assert.NotNull(result.Entities);
        Assert.Equal(3, result.Entities!.Count);
        Assert.Equal(3, result.TotalSize);
        Assert.Null(result.NextPageToken);

        Assert.Equal("tenants/t1", result.Entities[0].Parent);
        Assert.Equal("tenants/t2", result.Entities[1].Parent);
        Assert.Null(result.Entities[2].Parent);

        // The wrap mutates the elements the handler assembled: same summary instances, in place.
        Assert.Equal(mapped, result.Entities);
    }

    [Fact]
    public async Task List_EmptyResult_ReturnsResponseUnchanged() {
        var (repository, mapper) = CreateDoubles([]);
        mapper.Setup(m => m.Map<Entity, Summary>(It.IsAny<Entity>())).Returns(new Summary());

        using var services = BuildServices<Summary>(repository.Object, mapper.Object);
        var dispatcher = new InProcessRequestDispatcher(services);

        var result = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, Summary>, ListResultBase<Entity, Summary>>(
            new(new() { Parent = Parent }, null), CancellationToken.None);

        Assert.NotNull(result.Entities);
        Assert.Empty(result.Entities!);
        Assert.Equal(0, result.TotalSize);
        Assert.Null(result.NextPageToken);
    }

    [Fact]
    public async Task List_NonChildSummary_PassesThrough() {
        var rows = new[] {
            new Entity { Name = "e1", CanonicalName = "tenants/t1/hosts/e1" },
        };

        var mapped = new List<PlainSummary>();
        var (repository, mapper) = CreateDoubles(rows);
        mapper.Setup(m => m.Map<Entity, PlainSummary>(It.IsAny<Entity>()))
              .Returns((Entity e) => {
                   var summary = new PlainSummary { CanonicalName = "tenants/t1/hosts/h1" };
                   mapped.Add(summary);
                   return summary;
               });

        using var services = BuildServices<PlainSummary>(repository.Object, mapper.Object);
        var dispatcher = new InProcessRequestDispatcher(services);

        var result = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, PlainSummary>, ListResultBase<Entity, PlainSummary>>(
            new(new() { Parent = Parent }, null), CancellationToken.None);

        Assert.NotNull(result.Entities);
        Assert.Equal(mapped, result.Entities!);
    }

    [Fact]
    public async Task NullEntities_ReturnsContinuationResponse() {
        var advisor  = new ResourceListResponsePipelineAdvisor<Entity, Summary>();
        var ctx      = new AdviceContext(new ServiceCollection().BuildServiceProvider());
        var envelope = new ListResourceQueryRequest<Entity, Summary>(new(), null);
        var response = new ListResultBase<Entity, Summary> { Entities = null, TotalSize = 5 };
        var calls    = 0;

        var result = await advisor.AdviseAsync(ctx, envelope, _ => {
            calls++;
            return Task.FromResult(response);
        }, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Same(response, result);
        Assert.Null(result.Entities);
    }

    [Fact]
    public void Order_Anchors_ResponseFamily() {
        Assert.Equal(SecurityOrders.ResponseFamily, new ResourceListResponsePipelineAdvisor<Entity, Summary>().Order);
    }

    [Fact]
    public void AddResource_Registers_ClosedAdvisor_PerResource() {
        var services = new ServiceCollection();
        var registry = new ResourceRegistry();

        services.AddResource(new ResourceAttribute<Entity, Request, Detail, Summary>(), registry);

        Assert.Contains(services, service =>
            service.ServiceType
         == typeof(IRequestPipelineAdvisor<ListResourceQueryRequest<Entity, Summary>, ListResultBase<Entity, Summary>>)
         && service.ImplementationType == typeof(ResourceListResponsePipelineAdvisor<Entity, Summary>)
         && service.Lifetime == ServiceLifetime.Scoped);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [Trait("Category", "Integration")]
    public async Task List_UnavailableOrZeroEstimate_PaginatesWithoutExactFallback(long? estimate) {
        var rows = new[] {
            new Entity { Name = "e1", CanonicalName = "tenants/t1/hosts/e1" },
            new Entity { Name = "e2", CanonicalName = "tenants/t1/hosts/e2" },
        };
        var (repository, mapper) = CreateDoubles(rows);
        repository.Setup(r => r.EstimateCountAsync(
                              It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<long?>(estimate));
        mapper.Setup(m => m.Map<Entity, Summary>(It.IsAny<Entity>()))
              .Returns((Entity e) => new() { Name = e.Name, CanonicalName = e.CanonicalName });
        using var services = BuildServices<Summary>(repository.Object, mapper.Object,
            s => s.Configure<SchemataResourceOptions>(o => o.TotalSize = TotalSizeMode.Estimated));
        var dispatcher = new InProcessRequestDispatcher(services);

        var first = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, Summary>, ListResultBase<Entity, Summary>>(
            new(new() { Parent = Parent, PageSize = 1 }, null), CancellationToken.None);
        Assert.Equal(estimate is null ? null : (int?)0, first.TotalSize);
        Assert.Equal("e1", Assert.Single(first.Entities!).Name);
        Assert.NotNull(first.NextPageToken);
        var second = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, Summary>, ListResultBase<Entity, Summary>>(
            new(new() { Parent = Parent, PageSize = 1, PageToken = first.NextPageToken }, null), CancellationToken.None);
        Assert.Equal("e2", Assert.Single(second.Entities!).Name);
        Assert.Null(second.NextPageToken);
        repository.Verify(r => r.CountAsync(It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                                            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Never);
        repository.Verify(r => r.LongCountAsync(It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                                                It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task List_Estimated_UsesFilteredScopeBeforePagination() {
        var rows = new[] {
            new Entity { Name = "e1", CanonicalName = "tenants/t1/hosts/e1" },
            new Entity { Name = "e2", CanonicalName = "tenants/t1/hosts/e2" },
            new Entity { Name = "e3", CanonicalName = "tenants/t1/hosts/e3" },
        };
        var (repository, mapper) = CreateDoubles(rows);
        repository.As<IExpressionPredicateProvider<Entity>>()
                  .Setup(p => p.CanPush(It.IsAny<Expression<Func<Entity, bool>>>(), null))
                  .Returns(true);
        repository.Setup(r => r.EstimateCountAsync(
                              It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<Entity>, IQueryable<Entity>> query, CancellationToken _, QueryOptions _) => {
                      Assert.Equal(new[] { "e2", "e3" }, query(rows.AsQueryable()).Select(e => e.Name));
                      return new(20L);
                  });
        mapper.Setup(m => m.Map<Entity, Summary>(It.IsAny<Entity>()))
              .Returns((Entity e) => new() { Name = e.Name, CanonicalName = e.CanonicalName });
        var tree = Mock.Of<IExpressionTree>();
        var compiler = new Mock<IExpressionCompiler>();
        compiler.Setup(c => c.Parse("selected")).Returns(tree);
        compiler.Setup(c => c.Compile<Entity, bool>(tree, null))
                .Returns((Expression<Func<Entity, bool>>)(e => e.Name != "e1"));
        using var services = BuildServices<Summary>(repository.Object, mapper.Object, s => {
            s.Configure<SchemataResourceOptions>(o => {
                o.TotalSize = TotalSizeMode.Estimated;
                o.Expressions.Enable("test");
            });
            s.AddKeyedSingleton<IExpressionCompiler>("test", compiler.Object);
        });

        var dispatcher = new InProcessRequestDispatcher(services);
        var result = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, Summary>, ListResultBase<Entity, Summary>>(
            new(new() { Parent = Parent, Filter = "selected", PageSize = 1, Skip = 1 }, null), CancellationToken.None);

        Assert.Equal(20, result.TotalSize);
        Assert.Equal("e3", Assert.Single(result.Entities!).Name);
        Assert.Null(result.NextPageToken);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task List_None_PagesWithoutInvokingEitherCount() {
        var rows = new[] { new Entity { Name = "e1", CanonicalName = "tenants/t1/hosts/e1" } };
        var (repository, mapper) = CreateDoubles(rows);
        mapper.Setup(m => m.Map<Entity, Summary>(It.IsAny<Entity>()))
              .Returns((Entity e) => new() { Name = e.Name, CanonicalName = e.CanonicalName });
        using var services = BuildServices<Summary>(repository.Object, mapper.Object,
            s => s.Configure<SchemataResourceOptions>(o => o.TotalSize = TotalSizeMode.None));

        var dispatcher = new InProcessRequestDispatcher(services);
        var result = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, Summary>, ListResultBase<Entity, Summary>>(
            new(new() { Parent = Parent }, null), CancellationToken.None);

        Assert.Null(result.TotalSize);
        Assert.Equal("e1", Assert.Single(result.Entities!).Name);
        Assert.Null(result.NextPageToken);
        repository.Verify(r => r.EstimateCountAsync(It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                                                    It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Never);
        repository.Verify(r => r.CountAsync(It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                                            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Never);
        repository.Verify(r => r.LongCountAsync(It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                                                It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task List_EstimateExceedsWireRange_ClampsTotal() {
        var (repository, mapper) = CreateDoubles([]);
        repository.Setup(r => r.EstimateCountAsync(
                              It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<long?>(long.MaxValue));
        using var services = BuildServices<Summary>(repository.Object, mapper.Object,
            s => s.Configure<SchemataResourceOptions>(o => o.TotalSize = TotalSizeMode.Estimated));

        var dispatcher = new InProcessRequestDispatcher(services);
        var result = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, Summary>, ListResultBase<Entity, Summary>>(
            new(new() { Parent = Parent }, null), CancellationToken.None);

        Assert.Equal(int.MaxValue, result.TotalSize);
        Assert.Empty(result.Entities!);
        Assert.Null(result.NextPageToken);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task List_NegativeEstimate_RejectsInvalidTotal() {
        var (repository, mapper) = CreateDoubles([]);
        var estimated = false;
        repository.Setup(r => r.EstimateCountAsync(
                              It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(() => {
                      estimated = true;
                      return new(-1L);
                  });
        using var services = BuildServices<Summary>(repository.Object, mapper.Object,
            s => s.Configure<SchemataResourceOptions>(o => o.TotalSize = TotalSizeMode.Estimated));

        var dispatcher = new InProcessRequestDispatcher(services);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dispatcher.SendAsync<ListResourceQueryRequest<Entity, Summary>, ListResultBase<Entity, Summary>>(
                new(new() { Parent = Parent }, null), CancellationToken.None));
        Assert.True(estimated);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task List_NullSummary_Preserves_Source_Continuation() {
        var rows = new[] { "a", "b", "c", "d" }.Select(name => new Entity {
            Name = name, CanonicalName = $"tenants/t1/hosts/{name}",
        }).ToArray();
        var (repository, mapper) = CreateDoubles(rows);
        var materialized = new List<string[]>();
        repository.Setup(r => r.ListAsync(
                              It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<Entity>, IQueryable<Entity>> query, CancellationToken _, QueryOptions _) => {
                      var source = query(rows.AsQueryable()).ToArray();
                      materialized.Add(source.Select(entity => entity.Name!).ToArray());
                      return ToAsyncEnumerable(source);
                  });
        mapper.Setup(m => m.Map<Entity, PlainSummary>(It.IsAny<Entity>()))
              .Returns((Entity entity) => entity.Name == "c"
                   ? null
                   : new PlainSummary { Name = entity.Name, CanonicalName = entity.CanonicalName });
        using var services = BuildServices<PlainSummary>(repository.Object, mapper.Object);
        var dispatcher = new InProcessRequestDispatcher(services);

        var first = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, PlainSummary>, ListResultBase<Entity, PlainSummary>>(
            new(new() { Parent = Parent, PageSize = 2 }, null), CancellationToken.None);

        Assert.Equal(new[] { "a", "b" }, first.Entities!.Select(row => row.Name));
        Assert.Equal(4, first.TotalSize);
        Assert.NotNull(first.NextPageToken);
        Assert.Equal(new[] { new[] { "a", "b", "c" } }, materialized);
        mapper.Verify(m => m.Map<Entity, PlainSummary>(It.Is<Entity>(entity => entity.Name == "c")), Times.Never);

        var second = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, PlainSummary>, ListResultBase<Entity, PlainSummary>>(
            new(new() { Parent = Parent, PageSize = 2, PageToken = first.NextPageToken }, null), CancellationToken.None);

        Assert.Equal("d", Assert.Single(second.Entities!).Name);
        Assert.Equal(4, second.TotalSize);
        Assert.Null(second.NextPageToken);
        Assert.Equal(new[] { new[] { "a", "b", "c" }, new[] { "c", "d" } }, materialized);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task List_ExactSourceBoundary_OmitsContinuation() {
        var rows = new[] { "a", "b" }.Select(name => new Entity {
            Name = name, CanonicalName = $"tenants/t1/hosts/{name}",
        }).ToArray();
        var (repository, mapper) = CreateDoubles(rows);
        mapper.Setup(m => m.Map<Entity, PlainSummary>(It.IsAny<Entity>()))
              .Returns((Entity entity) => new PlainSummary { Name = entity.Name, CanonicalName = entity.CanonicalName });
        using var services = BuildServices<PlainSummary>(repository.Object, mapper.Object);
        var dispatcher = new InProcessRequestDispatcher(services);

        var result = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, PlainSummary>, ListResultBase<Entity, PlainSummary>>(
            new(new() { Parent = Parent, PageSize = 2 }, null), CancellationToken.None);

        Assert.Equal(new[] { "a", "b" }, result.Entities!.Select(row => row.Name));
        Assert.Equal(2, result.TotalSize);
        Assert.Null(result.NextPageToken);
    }

    [Theory]
    [InlineData(TotalSizeMode.Estimated)]
    [InlineData(TotalSizeMode.None)]
    [Trait("Category", "Integration")]
    public async Task List_ResidualWithoutExactTotal_StopsAtMatchingLookahead(TotalSizeMode mode) {
        var rows = Enumerable.Range(0, 100)
                             .Select(i => new Entity { Name = i.ToString("D3"), CanonicalName = $"tenants/t1/hosts/{i:D3}" })
                             .ToArray();
        var (repository, mapper) = CreateDoubles(rows);
        mapper.Setup(m => m.Map<Entity, Summary>(It.IsAny<Entity>()))
              .Returns((Entity e) => new() { Name = e.Name, CanonicalName = e.CanonicalName });
        var tree = Mock.Of<IExpressionTree>();
        var compiler = new Mock<IExpressionCompiler>();
        compiler.Setup(c => c.Parse("selected")).Returns(tree);
        compiler.Setup(c => c.Compile<Entity, bool>(tree, null))
                .Returns((Expression<Func<Entity, bool>>)(e => e.Name != "000"));
        var planner = new Mock<IExpressionPushdownPlanner>();
        planner.Setup(p => p.Plan(tree, It.IsAny<ExpressionCapabilities>(), typeof(Entity)))
               .Returns(new ExpressionPushdownPlan(null, tree));
        using var services = BuildServices<Summary>(repository.Object, mapper.Object, s => {
            s.Configure<SchemataResourceOptions>(o => {
                o.TotalSize = mode;
                o.Expressions.Enable("test");
            });
            s.AddKeyedSingleton<IExpressionCompiler>("test", compiler.Object);
            s.AddKeyedSingleton<IExpressionPushdownPlanner>("test", planner.Object);
            s.AddKeyedSingleton("test", new ExpressionLanguageDescriptor("test", FilteringMode.Residual, 3));
        });

        var dispatcher = new InProcessRequestDispatcher(services);
        var result = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, Summary>, ListResultBase<Entity, Summary>>(
            new(new() { Parent = Parent, Filter = "selected", PageSize = 1 }, null), CancellationToken.None);

        Assert.Null(result.TotalSize);
        Assert.Equal("001", Assert.Single(result.Entities!).Name);
        Assert.NotNull(result.NextPageToken);
        repository.Verify(r => r.EstimateCountAsync(It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                                                    It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Never);
        repository.Verify(r => r.CountAsync(It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                                            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Never);
        repository.Verify(r => r.LongCountAsync(It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                                                It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()), Times.Never);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task List_UsesSupplementedRegistrationPolicyAfterCallerMutationAndRejectedConflict() {
        var rows = Enumerable.Range(1, 4).Select(i => new Entity {
            Name = $"e{i}", CanonicalName = $"tenants/t1/hosts/e{i}",
        }).ToArray();
        var (repository, mapper) = CreateDoubles(rows);
        mapper.Setup(m => m.Map<Entity, PlainSummary>(It.IsAny<Entity>()))
              .Returns((Entity entity) => new PlainSummary { Name = entity.Name, CanonicalName = entity.CanonicalName });
        var schemata = new Core.SchemataOptions();
        var registrations = new ServiceCollection();
        var builder = new SchemataResourceBuilder(schemata, registrations);
        builder.Use<Entity, Request, Detail, PlainSummary>();
        ResourceAttribute? input = null;
        new SchemataResourceBuilder(schemata, registrations).Use<Entity, Request, Detail, PlainSummary>(null, resource => {
            input = resource;
            resource.DefaultPageSize = 2;
            resource.MaxPageSize = 3;
            resource.TotalSize = TotalSizeMode.None;
        });
        Assert.Throws<InvalidOperationException>(() => builder.Use<Entity, Request, Detail, PlainSummary>(null,
            resource => resource.DefaultPageSize = 9));
        input!.DefaultPageSize = 99;
        input.MaxPageSize = 99;
        input.TotalSize = TotalSizeMode.Exact;
        using var services = BuildServices<PlainSummary>(repository.Object, mapper.Object,
            collection => collection.AddSingleton(ResourceRegistry.GetOrAdd(schemata, registrations)));
        var dispatcher = new InProcessRequestDispatcher(services);
        var first = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, PlainSummary>, ListResultBase<Entity, PlainSummary>>(
            new(new() { Parent = Parent }, null), CancellationToken.None);
        Assert.Equal(new[] { "e1", "e2" }, first.Entities!.Select(entity => entity.Name));
        Assert.Null(first.TotalSize);
        Assert.NotNull(first.NextPageToken);
        var capped = await dispatcher.SendAsync<ListResourceQueryRequest<Entity, PlainSummary>, ListResultBase<Entity, PlainSummary>>(
            new(new() { Parent = Parent, PageSize = 99 }, null), CancellationToken.None);
        Assert.Equal(new[] { "e1", "e2", "e3" }, capped.Entities!.Select(entity => entity.Name));
        Assert.Null(capped.TotalSize);
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task List_Rejects_Continuation_Offset_Overflow_Before_Repository_IO() {
        var repository = new Mock<IRepository<Entity>>(MockBehavior.Strict);
        using var services = BuildServices<PlainSummary>(repository.Object, Mock.Of<ISimpleMapper>());
        var protector = services.GetRequiredService<IDataProtectionProvider>().CreateProtector(PageToken.ProtectionPurpose);
        var token = new PageToken {
            Collection = $"{typeof(Entity).Assembly.GetName().Name}:{typeof(Entity).FullName}",
            Caller = ProtectedContinuationCaller.Bind(null), Parent = Parent, Skip = int.MaxValue, PageSize = 1,
        }.ToString(protector);
        var dispatcher = new InProcessRequestDispatcher(services);
        await Assert.ThrowsAsync<ValidationException>(() => dispatcher.SendAsync<ListResourceQueryRequest<Entity, PlainSummary>, ListResultBase<Entity, PlainSummary>>(
            new(new() { Parent = Parent, PageToken = token, Skip = 1 }, null), CancellationToken.None));
        repository.VerifyNoOtherCalls();
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData("filter")]
    [InlineData("language")]
    [InlineData("order")]
    [InlineData("deleted")]
    public async Task List_Rejects_Changed_Protected_Parameters_Before_Repository_IO(string changed) {
        var repository = new Mock<IRepository<Entity>>(MockBehavior.Strict);
        using var services = BuildServices<PlainSummary>(repository.Object, Mock.Of<ISimpleMapper>());
        var protector = services.GetRequiredService<IDataProtectionProvider>().CreateProtector(PageToken.ProtectionPurpose);
        var token = new PageToken {
            Collection = $"{typeof(Entity).Assembly.GetName().Name}:{typeof(Entity).FullName}",
            Caller = ProtectedContinuationCaller.Bind(null), Parent = Parent,
        }.ToString(protector);
        var request = new ListRequest { Parent = Parent, PageToken = token };
        if (changed == "filter") request.Filter = "changed";
        if (changed == "language") request.Language = "other";
        if (changed == "order") request.OrderBy = "name";
        if (changed == "deleted") request.ShowDeleted = true;
        var dispatcher = new InProcessRequestDispatcher(services);
        await Assert.ThrowsAsync<ValidationException>(() => dispatcher.SendAsync<ListResourceQueryRequest<Entity, PlainSummary>, ListResultBase<Entity, PlainSummary>>(
            new(request, null), CancellationToken.None));
        repository.VerifyNoOtherCalls();
    }

    private static (Mock<IRepository<Entity>> Repository, Mock<ISimpleMapper> Mapper) CreateDoubles(Entity[] rows) {
        var repository = new Mock<IRepository<Entity>>();
        repository.Setup(r => r.ListAsync(
                              It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<Entity>, IQueryable<Entity>> query, CancellationToken _, QueryOptions _) =>
                      ToAsyncEnumerable(query(rows.AsQueryable())));
        repository.Setup(r => r.CountAsync(
                              It.IsAny<Func<IQueryable<Entity>, IQueryable<Entity>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<Entity>, IQueryable<Entity>> query, CancellationToken _, QueryOptions _) =>
                      new(query(rows.AsQueryable()).Count()));

        return (repository, new());
    }

    private static ServiceProvider BuildServices<TSummary>(
        IRepository<Entity> repository,
        ISimpleMapper       mapper,
        Action<IServiceCollection>? configure = null
    )
        where TSummary : class, ICanonicalName {
        var services = new ServiceCollection();
        services.AddSingleton(repository);
        services.AddSingleton(mapper);
        services.AddDataProtection();
        services.AddSingleton<ResourceOperationHandler<Entity, Request, Detail, TSummary>>();
        services.AddSingleton<
            IRequestHandler<ListResourceQueryRequest<Entity, TSummary>, ListResultBase<Entity, TSummary>>,
            DefaultListResourceHandler<Entity, Request, Detail, TSummary>>();
        services.AddSingleton<
            IRequestPipelineAdvisor<ListResourceQueryRequest<Entity, TSummary>, ListResultBase<Entity, TSummary>>>(
            new ResourceListResponsePipelineAdvisor<Entity, TSummary>());
        configure?.Invoke(services);

        return services.BuildServiceProvider();
    }

    private static async IAsyncEnumerable<T> ToAsyncEnumerable<T>(IEnumerable<T> source) {
        foreach (var item in source) {
            yield return item;
            await Task.Yield();
        }
    }

    #region Fixtures

    [CanonicalName("tenants/{tenant}/hosts/{host}")]
    public sealed class Entity : ICanonicalName
    {
        public string? Tenant        { get; set; } = TenantId;
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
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

    public sealed class Summary : ICanonicalName, IChild
    {
        public string? Parent { get; set; }

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    public sealed class PlainSummary : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    #endregion
}
