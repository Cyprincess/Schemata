using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Security.Skeleton;
using Schemata.Tests.Shared.Resources;
using Xunit;

namespace Schemata.Resource.Foundation.Tests;

public sealed class ResourceMissingAccessShould
{
    [Fact]
    public async Task Get_MissingTarget_Without_An_Access_Stage_Keeps_NotFound() {
        const string name = "students/absent";
        var services = new Mock<IKeyedServiceProvider>(MockBehavior.Strict);
        services.Setup(provider => provider.GetService(typeof(IEnumerable<IResourceGetRequestAdvisor<Student, Student>>)))
                .Returns(Array.Empty<IResourceGetRequestAdvisor<Student, Student>>());
        services.Setup(provider => provider.GetKeyedService(typeof(ResourceAccessStage), typeof(Student)))
                .Returns((object?)null);
        var repository = new Mock<IRepository<Student>>(MockBehavior.Strict);
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<Student>, IQueryable<Student>>>(),
                      CancellationToken.None, It.IsAny<QueryOptions>()))
                  .ReturnsAsync((Student?)null)
                  .Verifiable();
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services.Object, repository.Object, Mock.Of<ISimpleMapper>(MockBehavior.Strict));

        var error = await Assert.ThrowsAsync<NotFoundException>(() => handler.GetAsync(
            new GetRequest { Name = name }, null, new AdviceContext(services.Object), CancellationToken.None));

        Assert.Equal(name, Assert.Single(error.Details!.OfType<ResourceInfoDetail>()).ResourceName);
        repository.Verify();
    }

    [Fact]
    public async Task Malformed_Target_Is_Denied_Without_A_Parsed_Parent() {
        const string name = "not/a/canonical";
        var request = new GetRequest { Name = name };
        var resolver = new Mock<IPermissionResolver>(MockBehavior.Strict);
        resolver.Setup(r => r.Resolve(nameof(Operations.Get), typeof(EnrolledStudent))).Returns("resource.read");
        var access = new Mock<IAccessProvider<EnrolledStudent, GetRequest>>(MockBehavior.Strict);
        var order = new MockSequence();
        access.InSequence(order).Setup(provider => provider.HasAccessAsync(null,
                  It.Is<AccessContext<GetRequest>>(context => context.Stage == AccessStage.Target
                        && context.Name == name && ReferenceEquals(context.Request, request)), null, CancellationToken.None))
              .ReturnsAsync(AccessDecision.Indeterminate);
        access.InSequence(order).Setup(provider => provider.HasAccessAsync(null,
                  It.Is<AccessContext<GetRequest>>(context => context.Stage == AccessStage.Missing
                        && context.Name == name && context.Parent == null && ReferenceEquals(context.Request, request)),
                  null, CancellationToken.None))
              .ReturnsAsync(AccessDecision.Indeterminate);

        var error = await Assert.ThrowsAsync<PermissionDeniedException>(() => AuthorizeHelper.FinalizeMissingAsync(
            access.Object, resolver.Object, nameof(Operations.Get), request, name, null, CancellationToken.None));

        Assert.Equal("PERMISSION_DENIED", error.Status);
        Assert.Equal(name, Assert.Single(error.Details!.OfType<ResourceInfoDetail>()).ResourceName);
        access.Verify(provider => provider.HasAccessAsync(null,
            It.Is<AccessContext<GetRequest>>(context => context.Stage == AccessStage.Missing), null, CancellationToken.None), Times.Once);
    }

    [CanonicalName("schools/{school}/students/{student}")]
    public sealed class EnrolledStudent : ICanonicalName
    {
        public string? School        { get; set; }

        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }
}
