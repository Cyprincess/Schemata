using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Foundation;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Tests.Shared.Resources;
using Schemata.Abstractions.Resource;
using Schemata.Security.Skeleton;
using Schemata.Abstractions.Advisors;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

public class ResourceMissingAccessShould
{
    [CanonicalName("schools/{school}/students/{student}")]
    public sealed class EnrolledStudent : ICanonicalName
    {
        public string? School        { get; set; }

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    private static (Mock<IRepository<Student>> Repository, Mock<ISimpleMapper> Mapper) AbsentLoad() {
        var repository = new Mock<IRepository<Student>>();
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<Student>, IQueryable<Student>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .ReturnsAsync((Student?)null);
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        return (repository, mapper);
    }


    private static ResourceOperationHandler<Student, Student, Student, Student> Handler(
        IServiceProvider services,
        IRepository<Student>                     repository,
        ISimpleMapper                            mapper
    ) {
        return new(services, repository, mapper);
    }

    private static ServiceProvider Services<TEntity>(
        IAccessProvider<TEntity, GetRequest>?    get = null,
        IAccessProvider<TEntity, TEntity>?       update = null,
        IAccessProvider<TEntity, DeleteRequest>? delete = null,
        IResourceMutation<TEntity>?              mutation = null
    )
        where TEntity : class {
        var services = new ServiceCollection();
        services.AddSingleton(PermissionResolver());
        if (get is not null) {
            services.AddSingleton(get);
            services.AddKeyedScoped<ResourceAccessStage>(typeof(TEntity));
        }

        if (update is not null) {
            services.AddSingleton(update);
            services.AddKeyedScoped<ResourceAccessStage>(typeof(TEntity));
        }

        if (delete is not null) {
            services.AddSingleton(delete);
            services.AddKeyedScoped<ResourceAccessStage>(typeof(TEntity));
        }

        if (mutation is not null) services.AddSingleton(mutation);
        return services.BuildServiceProvider();
    }

    private static IPermissionResolver PermissionResolver() {
        var resolver = new Mock<IPermissionResolver>();
        resolver.Setup(r => r.Resolve(It.IsAny<string>(), It.IsAny<Type>())).Returns("resource.read");
        return resolver.Object;
    }

    [Fact]
    public async Task Get_MissingTarget_PermittedPolicy_DisclosesNotFound() {
        var (repository, mapper) = AbsentLoad();
        var access = new Mock<IAccessProvider<Student, GetRequest>>();
        access.Setup(provider => provider.HasAccessAsync(
                         It.IsAny<Student?>(),
                         It.IsAny<AccessContext<GetRequest>>(),
                         It.IsAny<ClaimsPrincipal?>(),
                         It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Allowed);
        using var services = Services<Student>(get: access.Object);
        var advice  = new AdviceContext(services);
        var handler = Handler(services, repository.Object, mapper.Object);

        await Assert.ThrowsAsync<NotFoundException>(
            () => handler.GetAsync(new GetRequest { Name = "students/absent" }, null, advice, CancellationToken.None));

        // A definite Allowed at the target stage discloses the absence directly.
        access.Verify(provider => provider.HasAccessAsync(
            null,
            It.Is<AccessContext<GetRequest>>(context => context.Stage == AccessStage.Target
                                                      && context.Operation == nameof(Operations.Get)
                                                      && context.Name == "students/absent"),
            It.IsAny<ClaimsPrincipal?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        access.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(AccessDecision.Denied)]
    [InlineData(AccessDecision.Indeterminate)]
    public async Task Get_MissingTarget_UnpermittedPolicy_ThrowsPermissionDenied(AccessDecision decision) {
        var (repository, mapper) = AbsentLoad();
        var access = new Mock<IAccessProvider<Student, GetRequest>>();
        access.Setup(provider => provider.HasAccessAsync(
                         It.IsAny<Student?>(),
                         It.IsAny<AccessContext<GetRequest>>(),
                         It.IsAny<ClaimsPrincipal?>(),
                         It.IsAny<CancellationToken>()))
              .ReturnsAsync(decision);
        using var services = Services<Student>(get: access.Object);
        var advice  = new AdviceContext(services);
        var handler = Handler(services, repository.Object, mapper.Object);

        var ex = await Assert.ThrowsAsync<PermissionDeniedException>(
            () => handler.GetAsync(new GetRequest { Name = "students/absent" }, new(new ClaimsIdentity("test")), advice, CancellationToken.None));

        Assert.Equal("PERMISSION_DENIED", ex.Status);
    }

    [Fact]
    public async Task Delete_MissingTarget_DeniedPolicy_FailsBeforeAllowMissingSuccess() {
        var (repository, mapper) = AbsentLoad();
        var access = new Mock<IAccessProvider<Student, DeleteRequest>>();
        access.Setup(provider => provider.HasAccessAsync(
                         It.IsAny<Student?>(),
                         It.IsAny<AccessContext<DeleteRequest>>(),
                         It.IsAny<ClaimsPrincipal?>(),
                         It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Denied);
        using var services = Services<Student>(delete: access.Object);
        var handler = Handler(services, repository.Object, mapper.Object);

        var ex = await Assert.ThrowsAsync<PermissionDeniedException>(
            () => handler.DeleteAsync("students/absent", null, new(new ClaimsIdentity("test")), new AdviceContext(services), CancellationToken.None, allowMissing: true));

        Assert.Equal("PERMISSION_DENIED", ex.Status);
    }

    [Fact]
    public async Task Update_MissingTarget_DeniedPolicy_FailsBeforeCreateOnMissing() {
        var (repository, mapper) = AbsentLoad();
        var access = new Mock<IAccessProvider<Student, Student>>();
        access.Setup(provider => provider.HasAccessAsync(
                         It.IsAny<Student?>(),
                         It.IsAny<AccessContext<Student>>(),
                         It.IsAny<ClaimsPrincipal?>(),
                         It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Denied);
        var owner = new Mock<IResourceMutation<Student>>(MockBehavior.Strict);
        using var services = Services<Student>(update: access.Object, mutation: owner.Object);
        var advice  = new AdviceContext(services);
        var handler = Handler(services, repository.Object, mapper.Object);

        var request = new Student {
            Name = "absent", CanonicalName = "students/absent", AllowMissing = true,
        };

        var ex = await Assert.ThrowsAsync<PermissionDeniedException>(
            () => handler.UpdateAsync("students/absent", request, new(new ClaimsIdentity("test")), advice, CancellationToken.None));

        Assert.Equal("PERMISSION_DENIED", ex.Status);
        repository.Verify(r => r.AddAsync(It.IsAny<Student>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Never);
        owner.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Get_MissingTarget_IndeterminateParentAllowed_DisclosesWithRealParent() {
        // Target undecidable, parent read-children policy permits: disclose, with the actual
        // collection parent derived from the child canonical name.
        var repository = new Mock<IRepository<EnrolledStudent>>();
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<EnrolledStudent>, IQueryable<EnrolledStudent>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .ReturnsAsync((EnrolledStudent?)null);
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        var access = new Mock<IAccessProvider<EnrolledStudent, GetRequest>>();
        access.SetupSequence(provider => provider.HasAccessAsync(
                       It.IsAny<EnrolledStudent?>(),
                       It.IsAny<AccessContext<GetRequest>>(),
                       It.IsAny<ClaimsPrincipal?>(),
                       It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Indeterminate)
              .ReturnsAsync(AccessDecision.Allowed);
        using var services = Services<EnrolledStudent>(get: access.Object);
        var advice  = new AdviceContext(services);
        var handler = new ResourceOperationHandler<EnrolledStudent, EnrolledStudent, EnrolledStudent, EnrolledStudent>(services, repository.Object, mapper.Object);

        await Assert.ThrowsAsync<NotFoundException>(
            () => handler.GetAsync(new GetRequest { Name = "schools/alpha/students/absent" }, null, advice, CancellationToken.None));

        access.Verify(provider => provider.HasAccessAsync(
            null,
            It.Is<AccessContext<GetRequest>>(context => context.Stage == AccessStage.Missing
                                                      && context.Name == "schools/alpha/students/absent"
                                                      && context.Parent == "schools/alpha"),
            It.IsAny<ClaimsPrincipal?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Get_MissingTarget_With_Indeterminate_Target_And_Fallback_ThrowsPermissionDenied() {
        var (repository, mapper) = AbsentLoad();
        var access = new Mock<IAccessProvider<Student, GetRequest>>();
        access.SetupSequence(provider => provider.HasAccessAsync(
                       It.IsAny<Student?>(),
                       It.IsAny<AccessContext<GetRequest>>(),
                       It.IsAny<ClaimsPrincipal?>(),
                       It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Indeterminate)
              .ReturnsAsync(AccessDecision.Indeterminate);
        using var services = Services<Student>(get: access.Object);
        var advice  = new AdviceContext(services);
        var handler = Handler(services, repository.Object, mapper.Object);

        var ex = await Assert.ThrowsAsync<PermissionDeniedException>(
            () => handler.GetAsync(new GetRequest { Name = "students/absent" }, new(new ClaimsIdentity("test")), advice, CancellationToken.None));

        Assert.Equal("PERMISSION_DENIED", ex.Status);
        access.Verify(provider => provider.HasAccessAsync(null,
            It.Is<AccessContext<GetRequest>>(context => context.Stage == AccessStage.Target && context.Name == "students/absent"),
            It.IsAny<ClaimsPrincipal?>(), CancellationToken.None), Times.Once);
        access.Verify(provider => provider.HasAccessAsync(null,
            It.Is<AccessContext<GetRequest>>(context => context.Stage == AccessStage.Missing && context.Name == "students/absent" && context.Parent == null),
            It.IsAny<ClaimsPrincipal?>(), CancellationToken.None), Times.Once);
        access.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Get_MissingTarget_TargetDenied_ThrowsWithoutMissingConsultation() {
        // A definite target denial terminates immediately — the parent policy is never consulted.
        var (repository, mapper) = AbsentLoad();
        var access = new Mock<IAccessProvider<Student, GetRequest>>();
        access.Setup(provider => provider.HasAccessAsync(
                         It.IsAny<Student?>(),
                         It.Is<AccessContext<GetRequest>>(context => context.Stage == AccessStage.Target),
                         It.IsAny<ClaimsPrincipal?>(),
                         It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Denied);
        using var services = Services<Student>(get: access.Object);
        var advice  = new AdviceContext(services);
        var handler = Handler(services, repository.Object, mapper.Object);

        await Assert.ThrowsAsync<PermissionDeniedException>(
            () => handler.GetAsync(new GetRequest { Name = "students/absent" }, new(new ClaimsIdentity("test")), advice, CancellationToken.None));

        access.Verify(provider => provider.HasAccessAsync(
            It.IsAny<Student?>(),
            It.Is<AccessContext<GetRequest>>(context => context.Stage == AccessStage.Missing),
            It.IsAny<ClaimsPrincipal?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }
}
