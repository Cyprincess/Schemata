using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Resource.Foundation;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Expressions.Skeleton;
using Schemata.Mapping.Skeleton;
using Xunit;

namespace Schemata.Resource.Tests;

public class ResourceOperationHandlerUpdateShould
{
    [Trait("Layer", "Unit")]
    [Fact]
    public async Task AllowMissing_Creates_Through_Mutation_Owner_Without_Repository_Writes() {
        var request = new Student { Name = "missing", CanonicalName = "students/missing", AllowMissing = true };
        var prepared = new Student { Name = "missing", CanonicalName = "students/missing" };
        var (repository, unit) = MissingRepository<Student>();
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(m => m.Map<Student, Student>(request)).Returns(prepared);
        mapper.Setup(m => m.Map<Student, Student>(prepared)).Returns(prepared);
        var owner = new Mock<IResourceMutation<Student>>(MockBehavior.Strict);
        owner.Setup(o => o.GetIsolationLevel(Operations.Create)).Returns(System.Data.IsolationLevel.Serializable);
        repository.Setup(r => r.Begin(System.Data.IsolationLevel.Serializable)).Returns(unit.Object);
        owner.Setup(o => o.CreateAsync(prepared, It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
             .Callback((Student entity, IUnitOfWork? _, CancellationToken _) => entity.FullName = "Domain result")
             .ReturnsAsync(MutationResult.Applied);
        using var services = new ServiceCollection().AddSingleton(owner.Object).BuildServiceProvider();
        var advice = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(services, repository.Object, mapper.Object);

        var result = await handler.UpdateAsync("students/missing", request, null, advice, CancellationToken.None);

        Assert.Equal("Domain result", result.Detail!.FullName);
        repository.Verify(r => r.Begin(System.Data.IsolationLevel.Serializable), Times.Once);
        owner.Verify(o => o.CreateAsync(prepared, unit.Object, It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(r => r.AddAsync(It.IsAny<Student>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Never);
        repository.Verify(r => r.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        unit.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("w2", "acme", "tenants/acme/widgets/w2")]
    [InlineData("w1", "other", "tenants/other/widgets/w1")]
    [InlineData("w1", "acme", "tenants/other/widgets/w1")]
    public async Task Allow_Missing_Rejects_An_Identity_Changed_By_The_Create_Owner(
        string leaf, string parent, string canonical) {
        const string target = "tenants/acme/widgets/w1";
        var request = new Widget { AllowMissing = true, Tenant = "source", Parent = "tenants/source" };
        var entity = new Widget();
        var (repository, unit) = MissingRepository<Widget>();
        var mapper = new Mock<ISimpleMapper>();
        mapper.Setup(m => m.Map<Widget, Widget>(request)).Returns(entity);
        mapper.Setup(m => m.Map<Widget, Widget>(entity)).Returns(entity);
        var owner = ResourceMutationMock.Create<Widget>();
        owner.Setup(m => m.CreateAsync(entity, unit.Object, CancellationToken.None))
             .Callback(() => {
                 entity.Name = leaf;
                 entity.Tenant = parent;
                 entity.CanonicalName = canonical;
             })
             .ReturnsAsync(MutationResult.Applied);
        using var services = Services<Widget, Widget, Widget>(owner);
        var handler = new ResourceOperationHandler<Widget, Widget, Widget, Widget>(services, repository.Object, mapper.Object);

        await Assert.ThrowsAsync<InvalidArgumentException>(
            () => handler.UpdateAsync(target, request, null, new AdviceContext(services), CancellationToken.None));

        Assert.Equal(target, request.CanonicalName);
        unit.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        unit.Verify(u => u.DisposeAsync(), Times.Once);
    }

    [Fact]
    public async Task MissingResource_WithAllowMissing_CreatesThroughTheCreatePipeline() {
        var request = new Student {
            Name = "missing",
            CanonicalName = "students/missing",
            FullName = "Created",
            UpdateMask = "full_name",
            AllowMissing = true,
        };
        var entity = new Student { Name = "missing", CanonicalName = "students/missing" };
        var detail = new Student { Name = "missing", CanonicalName = "students/missing" };

        var (repository, unit) = MissingRepository<Student>();
        var owner = ResourceMutationMock.Create<Student>();

        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(m => m.Map<Student, Student>(request)).Returns(entity);
        mapper.Setup(m => m.Map<Student, Student>(entity)).Returns(detail);

        var createCalled = false;
        var create = new Mock<IResourceCreateRequestAdvisor<Student, Student, Student>>();
        create.SetupGet(advisor => advisor.Order).Returns(0);
        create.Setup(advisor => advisor.AdviseAsync(
                    It.IsAny<AdviceContext>(),
                    It.IsAny<Student>(),
                    It.IsAny<ResourceRequestContainer<Student>>(),
                    It.IsAny<ClaimsPrincipal?>(),
                    It.IsAny<HandledResponse<CreateResultBase<Student>>>(),
                    It.IsAny<CancellationToken>()))
              .Callback(() => createCalled = true)
              .Returns(Task.FromResult(AdviseResult.Continue));
        using var services = Services<Student, Student, Student>(owner, create: create.Object);
        var advice = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, repository.Object, mapper.Object);

        var result = await handler.UpdateAsync("students/missing", request, null, advice, CancellationToken.None);

        Assert.True(createCalled);
        Assert.Same(detail, result.Detail);
        owner.Verify(o => o.CreateAsync(entity, unit.Object, CancellationToken.None), Times.Once);
        repository.Verify(r => r.AddAsync(It.IsAny<Student>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Never);
        repository.Verify(r => r.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        mapper.Verify(m => m.Map<Student, Student>(request, It.IsAny<Student>(), It.IsAny<IEnumerable<string>>()), Times.Never);
    }

    [Fact]
    public async Task MissingChildResource_WithAllowMissing_AppliesLeafAndParentPredicatesToCreateContainer() {
        var request = new Widget { Name = "w1", AllowMissing = true };
        var entity  = new Widget { Name = "w1", Tenant = "acme", CanonicalName = "tenants/acme/widgets/w1" };
        var detail  = new Widget { Name = "w1", Tenant = "acme", CanonicalName = "tenants/acme/widgets/w1" };

        var (repository, unit) = MissingRepository<Widget>();
        var owner = ResourceMutationMock.Create<Widget>();

        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(m => m.Map<Widget, Widget>(request)).Returns(entity);
        mapper.Setup(m => m.Map<Widget, Widget>(entity)).Returns(detail);

        ResourceRequestContainer<Widget>? captured = null;
        var create = new Mock<IResourceCreateRequestAdvisor<Widget, Widget, Widget>>();
        create.SetupGet(advisor => advisor.Order).Returns(0);
        create.Setup(advisor => advisor.AdviseAsync(
                     It.IsAny<AdviceContext>(),
                     It.IsAny<Widget>(),
                     It.IsAny<ResourceRequestContainer<Widget>>(),
                     It.IsAny<ClaimsPrincipal?>(),
                     It.IsAny<HandledResponse<CreateResultBase<Widget>>>(),
                     It.IsAny<CancellationToken>()))
              .Callback((AdviceContext context, Widget request, ResourceRequestContainer<Widget> container, ClaimsPrincipal? principal, HandledResponse<CreateResultBase<Widget>> handled, CancellationToken cancellationToken) => {
                   captured = container;
               })
              .Returns(Task.FromResult(AdviseResult.Continue));

        using var services = Services<Widget, Widget, Widget>(owner, create: create.Object);
        var advice = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Widget, Widget, Widget, Widget>(
            services, repository.Object, mapper.Object);

        var result = await handler.UpdateAsync("tenants/acme/widgets/w1", request, null, advice, CancellationToken.None);

        Assert.Same(detail, result.Detail);
        Assert.NotNull(captured);

        var sample = new[] {
            new Widget { Name = "w1", Tenant = "acme" },
            new Widget { Name = "w1", Tenant = "other" },
            new Widget { Name = "w2", Tenant = "acme" },
        }.AsQueryable();

        var match = Assert.Single(captured!.Query(sample));
        Assert.Equal("w1", match.Name);
        Assert.Equal("acme", match.Tenant);
        owner.Verify(o => o.CreateAsync(entity, unit.Object, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task MissingResource_WithAllowMissing_RunsCreatePipelineInCreateOrder() {
        var request = new Student { Name = "missing", AllowMissing = true };
        var entity  = new Student { Name = "missing", CanonicalName = "students/missing" };
        var detail  = new Student { Name = "missing", CanonicalName = "students/missing" };

        var (repository, unit) = MissingRepository<Student>();
        var owner = ResourceMutationMock.Create<Student>();

        var sequence = new MockSequence();

        var createRequest = new Mock<IResourceCreateRequestAdvisor<Student, Student, Student>>(MockBehavior.Strict);
        createRequest.SetupGet(advisor => advisor.Order).Returns(0);
        createRequest.InSequence(sequence)
                     .Setup(advisor => advisor.AdviseAsync(
                              It.IsAny<AdviceContext>(),
                              request,
                              It.IsAny<ResourceRequestContainer<Student>>(),
                              It.IsAny<ClaimsPrincipal?>(),
                              It.IsAny<HandledResponse<CreateResultBase<Student>>>(),
                              It.IsAny<CancellationToken>()))
                     .Returns(Task.FromResult(AdviseResult.Continue));

        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.InSequence(sequence)
              .Setup(m => m.Map<Student, Student>(request))
              .Returns(entity);
        mapper.Setup(m => m.Map<Student, Student>(entity)).Returns(detail);

        var create = new Mock<IResourceCreateAdvisor<Student, Student, Student>>(MockBehavior.Strict);
        create.SetupGet(advisor => advisor.Order).Returns(0);
        create.InSequence(sequence)
              .Setup(advisor => advisor.AdviseAsync(
                       It.IsAny<AdviceContext>(),
                       request,
                       entity,
                       It.IsAny<ClaimsPrincipal?>(),
                       It.IsAny<HandledResponse<CreateResultBase<Student>>>(),
                       It.IsAny<CancellationToken>()))
              .Returns(Task.FromResult(AdviseResult.Continue));

        using var services = Services<Student, Student, Student>(owner, create: createRequest.Object, createEntity: create.Object);
        var advice = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, repository.Object, mapper.Object);

        var result = await handler.UpdateAsync("students/missing", request, null, advice, CancellationToken.None);

        Assert.Same(detail, result.Detail);
        createRequest.Verify(advisor => advisor.AdviseAsync(
                                 It.IsAny<AdviceContext>(),
                                 request,
                                 It.IsAny<ResourceRequestContainer<Student>>(),
                                 It.IsAny<ClaimsPrincipal?>(),
                                 It.IsAny<HandledResponse<CreateResultBase<Student>>>(),
                                 It.IsAny<CancellationToken>()), Times.Once);
        mapper.Verify(m => m.Map<Student, Student>(request), Times.Once);
        create.Verify(advisor => advisor.AdviseAsync(
                          It.IsAny<AdviceContext>(),
                          request,
                          entity,
                          It.IsAny<ClaimsPrincipal?>(),
                          It.IsAny<HandledResponse<CreateResultBase<Student>>>(),
                          It.IsAny<CancellationToken>()), Times.Once);
        owner.Verify(o => o.CreateAsync(entity, unit.Object, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task MissingResource_WithoutAllowMissing_ThrowsNotFound() {
        var (repository, _) = MissingRepository<Student>();
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        using var services = Services<Student, Student, Student>();
        var advice = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, repository.Object, mapper.Object);

        await Assert.ThrowsAsync<NotFoundException>(() => handler.UpdateAsync(
            "students/missing", new() { AllowMissing = false }, null, advice, CancellationToken.None));
    }

    [Fact]
    public async Task MissingResource_WithoutAllowMissingContract_ThrowsNotFound() {
        var (repository, _) = MissingRepository<Student>();
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        using var services = Services<Student, RequestWithoutAllowMissing, Student>();
        var advice = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, RequestWithoutAllowMissing, Student, Student>(
            services, repository.Object, mapper.Object);

        await Assert.ThrowsAsync<NotFoundException>(() => handler.UpdateAsync(
            "students/missing", new(), null, advice, CancellationToken.None));
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task CreateCoreAsync_Writes_Through_Mutation_Owner_Without_Repository_Commit() {
        var request = new Student { Name = "s1" };
        var detail  = new Student { Name = "s1", CanonicalName = "students/s1" };

        var repository = new Mock<IRepository<Student>>();
        var unit       = UnitOfWorkMock.Create();
        repository.Setup(r => r.Begin()).Returns(unit.Object);
        var owner = ResourceMutationMock.Create<Student>();

        var mapper = new Mock<ISimpleMapper>();
        mapper.Setup(m => m.Map<Student, Student>(It.IsAny<Student>())).Returns(detail);

        using var services = Services<Student, Student, Student>(owner);
        var advice = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, repository.Object, mapper.Object);

        var result = await handler.CreateCoreAsync(advice, request, null, CancellationToken.None);

        Assert.Same(detail, result.Detail);
        owner.Verify(o => o.CreateAsync(It.IsAny<Student>(), unit.Object, CancellationToken.None), Times.Once);
        repository.Verify(r => r.AddAsync(It.IsAny<Student>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Never);
        repository.Verify(r => r.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        unit.Verify(u => u.CommitAsync(CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task NullDetailMapping_ThrowsInvalidOperation() {
        var request = new Student { Name = "s1" };
        var entity  = new Student { Name = "s1", CanonicalName = "students/s1" };

        var (repository, unit) = LoadedRepository(entity);
        var owner = ResourceMutationMock.Create<Student>();

        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(m => m.Map<Student, Student>(request, entity));
        mapper.Setup(m => m.Map<Student, Student>(entity)).Returns((Student?)null);

        using var services = Services<Student, Student, Student>(owner);
        var advice  = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, repository.Object, mapper.Object);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.UpdateAsync("students/s1", request, null, advice, CancellationToken.None));

        Assert.Contains(typeof(Student).FullName!, ex.Message);
        owner.Verify(o => o.UpdateAsync(entity, unit.Object, Operations.Update, CancellationToken.None), Times.Once);
        unit.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Trait("Layer", "Unit")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Update_WhenDetailMappingThrows_DoesNotCommit(bool identified) {
        var entity  = new Student { Name = "s1", CanonicalName = "students/s1" };
        var request = new Student { FullName = "Renamed" };

        var (repository, unit) = LoadedRepository(entity);
        var owner = ResourceMutationMock.Create<Student>();

        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(m => m.Map<Student, Student>(request, entity));
        mapper.Setup(m => m.Map<Student, Student>(entity)).Throws(new InvalidOperationException("detail mapping failed"));

        using var services = Services<Student, Student, Student>(owner);
        var advice  = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, repository.Object, mapper.Object);
        var execution = identified ? new ResourceDispatchExecution() : null;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => handler.UpdateAsync("students/s1", request, null, advice, CancellationToken.None, execution));

        owner.Verify(o => o.UpdateAsync(entity, unit.Object, Operations.Update, CancellationToken.None), Times.Once);
        unit.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        if (execution is not null) {
            Assert.Equal(ResourceDispatchOutcome.RolledBack, execution.Outcome);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("*")]
    public async Task OmittedOrWildcardMask_Preserves_Loaded_System_Fields(string? mask) {
        var uid       = Guid.NewGuid();
        var timestamp = Guid.NewGuid();
        var entity = new Student {
            Name = "s1", CanonicalName = "students/s1", Uid = uid, Timestamp = timestamp, Age = 7,
        };
        var request = new Student { FullName = "Renamed", Age = 42, UpdateMask = mask };

        var (repository, unit) = LoadedRepository(entity);
        var owner      = ResourceMutationMock.Create<Student>();
        var mapper     = MergingMapper<Student>();

        using var services = Services<Student, Student, Student>(owner);
        var advice  = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, repository.Object, mapper.Object);

        var result = await handler.UpdateAsync("students/s1", request, null, advice, CancellationToken.None);

        Assert.Equal(uid, entity.Uid);
        Assert.Equal(timestamp, entity.Timestamp);
        Assert.Equal("s1", entity.Name);
        Assert.Equal("Renamed", entity.FullName);
        Assert.Equal(42, entity.Age);
        Assert.Same(entity, result.Detail);
        owner.Verify(o => o.UpdateAsync(entity, unit.Object, Operations.Update, CancellationToken.None), Times.Once);
    }

    [Theory]
    [InlineData("uid")]
    [InlineData("owner")]
    public async Task SystemOnlyMask_Preserves_Business_And_System_Fields(string mask) {
        var uid       = Guid.NewGuid();
        var timestamp = Guid.NewGuid();
        var entity = new OwnedStudent {
            Name = "s1", CanonicalName = "students/s1", Uid = uid, Timestamp = timestamp,
            Owner = "loaded-owner", FullName = "Original", Age = 7,
        };
        var request = new OwnedStudent {
            FullName = "Renamed", Age = 42, Owner = "replacement-owner", UpdateMask = mask,
        };

        var (repository, _) = LoadedRepository(entity);
        var owner      = ResourceMutationMock.Create<OwnedStudent>();
        var mapper     = MergingMapper<OwnedStudent>();

        using var services = Services<OwnedStudent, OwnedStudent, OwnedStudent>(owner);
        var advice  = new AdviceContext(services);
        var handler = new ResourceOperationHandler<OwnedStudent, OwnedStudent, OwnedStudent, OwnedStudent>(
            services, repository.Object, mapper.Object);

        await handler.UpdateAsync("students/s1", request, null, advice, CancellationToken.None);

        Assert.Equal(uid, entity.Uid);
        Assert.Equal(timestamp, entity.Timestamp);
        Assert.Equal("loaded-owner", entity.Owner);
        Assert.Equal("Original", entity.FullName);
        Assert.Equal(7, entity.Age);
    }

    [Fact]
    public async Task ExplicitMask_Preserves_System_Fields_Named_In_The_Mask() {
        var uid       = Guid.NewGuid();
        var timestamp = Guid.NewGuid();
        var entity = new Student {
            Name = "s1", CanonicalName = "students/s1", Uid = uid, Timestamp = timestamp, Age = 7,
        };
        var request = new Student { FullName = "Renamed", Age = 42, UpdateMask = "uid,full_name" };

        var (repository, _) = LoadedRepository(entity);
        var owner      = ResourceMutationMock.Create<Student>();
        var mapper     = MergingMapper<Student>();

        using var services = Services<Student, Student, Student>(owner);
        var advice  = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, repository.Object, mapper.Object);

        await handler.UpdateAsync("students/s1", request, null, advice, CancellationToken.None);

        Assert.Equal(uid, entity.Uid);
        Assert.Equal(timestamp, entity.Timestamp);
        Assert.Equal("Renamed", entity.FullName);
        Assert.Equal(7, entity.Age);
    }

    [Fact]
    public async Task WildcardMask_Clears_Default_And_Nullable_Business_Fields_While_Retaining_System_And_Parent_Fields() {
        var uid       = Guid.NewGuid();
        var timestamp = Guid.NewGuid();
        var entity = new Widget {
            Name = "w1", CanonicalName = "tenants/acme/widgets/w1", Tenant = "acme",
            Uid = uid, Timestamp = timestamp, Label = "KeepMe", Count = 42,
        };
        var request = new Widget { Label = null, Count = 0, UpdateMask = "*" };

        var (repository, _) = LoadedRepository(entity);
        var owner  = ResourceMutationMock.Create<Widget>();
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(m => m.Map<Widget, Widget>(request, entity, It.IsAny<IEnumerable<string>>()))
              .Callback((Widget src, Widget dst, IEnumerable<string> _) => {
                  dst.Label     = src.Label;
                  dst.Count     = src.Count;
                  dst.Tenant    = src.Tenant;
                  dst.Parent    = src.Parent;
                  dst.Name      = src.Name;
                  dst.Uid       = src.Uid;
                  dst.Timestamp = src.Timestamp;
              });
        mapper.Setup(m => m.Map<Widget, Widget>(entity)).Returns(entity);

        using var services = Services<Widget, Widget, Widget>(owner);
        var advice  = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Widget, Widget, Widget, Widget>(
            services, repository.Object, mapper.Object);

        await handler.UpdateAsync("tenants/acme/widgets/w1", request, null, advice, CancellationToken.None);

        Assert.Null(entity.Label);
        Assert.Equal(0, entity.Count);
        Assert.Equal("acme", entity.Tenant);
        Assert.Equal("w1", entity.Name);
        Assert.Equal(uid, entity.Uid);
        Assert.Equal(timestamp, entity.Timestamp);
        mapper.Verify(m => m.Map<Widget, Widget>(request, entity), Times.Never);
        mapper.Verify(m => m.Map<Widget, Widget>(request, entity, It.Is<IEnumerable<string>>(f => f.Contains(nameof(Widget.Label)) && f.Contains(nameof(Widget.Count)))), Times.Once);
    }

    [Fact]
    public async Task MissingChildResource_WithAllowMissing_Preserves_Parent_Properties_Into_CreateMissing() {
        var request = new Widget { Name = "w1", Tenant = "acme", Parent = "tenants/acme", AllowMissing = true };
        string? observedTenant = null;
        string? observedParent = null;

        var (repository, _) = MissingRepository<Widget>();
        var owner  = ResourceMutationMock.Create<Widget>();
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(m => m.Map<Widget, Widget>(It.IsAny<Widget>())).Returns((Widget src) => src);
        mapper.Setup(m => m.Map<Widget, Widget>(request))
              .Callback((Widget src) => {
                  observedTenant = src.Tenant;
                  observedParent = src.Parent;
              })
              .Returns(new Widget { Name = "w1", Tenant = "acme", CanonicalName = "tenants/acme/widgets/w1" });

        using var services = Services<Widget, Widget, Widget>(owner);
        var advice  = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Widget, Widget, Widget, Widget>(
            services, repository.Object, mapper.Object);

        await handler.UpdateAsync("tenants/acme/widgets/w1", request, null, advice, CancellationToken.None);

        Assert.Equal("acme", observedTenant);
        Assert.Equal("tenants/acme", observedParent);
    }

    [Fact]
    public async Task List_ResidualScanLimitExceeded_Maps_To_FailedPreconditionException() {
        var repository = new Mock<IRepository<Student>>();
        repository.Setup(r => r.ListAsync(
                              It.IsAny<Func<IQueryable<Student>, IQueryable<Student>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(Stream(new Student { FullName = "a" }, new Student { FullName = "b" }, new Student { FullName = "c" }));

        var compiler = new Mock<IExpressionCompiler>();
        var tree     = Mock.Of<IExpressionTree>();
        compiler.Setup(c => c.Parse("full_name = 'c'")).Returns(tree);
        compiler.Setup(c => c.Compile<Student, bool>(tree, null)).Returns(s => s.FullName == "c");

        var planner = new Mock<IExpressionPushdownPlanner>();
        planner.Setup(p => p.Plan(tree, It.IsAny<ExpressionCapabilities>(), typeof(Student)))
               .Returns(new ExpressionPushdownPlan(null, tree));

        var services = new ServiceCollection();
        services.AddDataProtection();
        services.Configure<SchemataResourceOptions>(o => o.Expressions.Enable("aip"));
        services.AddKeyedSingleton("aip", new ExpressionLanguageDescriptor("aip", FilteringMode.Residual, 2));
        services.AddKeyedSingleton("aip", compiler.Object);
        services.AddKeyedSingleton("aip", planner.Object);
        await using var provider = services.BuildServiceProvider();

        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            provider, repository.Object, Mock.Of<ISimpleMapper>());

        var error = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => handler.ListAsync(new() { Filter = "full_name = 'c'", Language = "aip" }, null, new(provider), CancellationToken.None));

        Assert.Equal(412, error.Code);
    }

    private static async IAsyncEnumerable<T> Stream<T>(params T[] items) {
        await Task.Yield();
        foreach (var item in items) {
            yield return item;
        }
    }

    private static (Mock<IRepository<T>> Repository, Mock<IUnitOfWork> Unit) LoadedRepository<T>(T entity) where T : class {
        var unit       = UnitOfWorkMock.Create();
        var repository = UnitOfWorkMock.Repository<T>(unit);
        repository.Setup(r => r.SingleOrDefaultAsync(
                              It.IsAny<Func<IQueryable<T>, IQueryable<T>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<T?>(entity));
        return (repository, unit);
    }

    // Mirrors the adapters' shared SimpleMapperHelper.MapMerging: a populated source member
    // (including a value-type default like Guid.Empty) overwrites the destination.
    private static Mock<ISimpleMapper> MergingMapper<T>() where T : class {
        var mapper = new Mock<ISimpleMapper>();
        mapper.Setup(m => m.Map<T, T>(It.IsAny<T>(), It.IsAny<T>()))
              .Callback((T source, T destination) => MergePopulated(source, destination, null));
        mapper.Setup(m => m.Map<T, T>(
                   It.IsAny<T>(), It.IsAny<T>(), It.IsAny<IEnumerable<string>>()))
              .Callback((T source, T destination, IEnumerable<string> fields)
                         => MergePopulated(source, destination, fields.ToHashSet()));
        mapper.Setup(m => m.Map<T, T>(It.IsAny<T>())).Returns((T source) => source);
        return mapper;
    }

    private static void MergePopulated<T>(T source, T destination, ISet<string>? fields) where T : class {
        foreach (var property in typeof(T).GetProperties()) {
            if (!property.CanWrite || fields is not null && !fields.Contains(property.Name)) {
                continue;
            }

            var value = property.GetValue(source);
            if (value is null || value is string text && string.IsNullOrWhiteSpace(text)) {
                continue;
            }

            property.SetValue(destination, value);
        }
    }

    private static (Mock<IRepository<T>> Repository, Mock<IUnitOfWork> Unit) MissingRepository<T>() where T : class {
        var unit       = UnitOfWorkMock.Create();
        var repository = UnitOfWorkMock.Repository<T>(unit);
        repository.Setup(r => r.SingleOrDefaultAsync(
                              It.IsAny<Func<IQueryable<T>, IQueryable<T>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<T?>((T?)null));
        return (repository, unit);
    }

    private static ServiceProvider Services<TEntity, TRequest, TDetail>(
        Mock<IResourceMutation<TEntity>>?                 mutation = null,
        IResourceCreateRequestAdvisor<TEntity, TRequest, TDetail>? create = null,
        IResourceCreateAdvisor<TEntity, TRequest, TDetail>?        createEntity = null
    )
        where TEntity : class, ICanonicalName
        where TRequest : class, ICanonicalName
        where TDetail : class, ICanonicalName
    {
        var services = new ServiceCollection();
        if (mutation is not null) {
            services.AddSingleton(mutation.Object);
        }

        if (create is not null) {
            services.AddSingleton(create);
        }

        if (createEntity is not null) {
            services.AddSingleton(createEntity);
        }

        return services.BuildServiceProvider();
    }

    [CanonicalName("students/{student}")]
    public sealed class OwnedStudent : Student, IOwnable
    {
        public string? Owner { get; set; }
    }

    private sealed class RequestWithoutAllowMissing : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    [CanonicalName("tenants/{tenant}/widgets/{widget}")]
    public sealed class Widget : ICanonicalName, IChild, IAllowMissing, IUpdateMask, IIdentifier, IConcurrency
    {
        public string? Tenant { get; set; }
        public string? Parent { get; set; }
        public string? Label  { get; set; }
        public int     Count  { get; set; }

        public bool    AllowMissing { get; set; }
        public string? UpdateMask   { get; set; }

        public Guid    Uid           { get; set; }
        public Guid    Timestamp     { get; set; }
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }
}
