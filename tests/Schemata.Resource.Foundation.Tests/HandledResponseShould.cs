using System;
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
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Tests.Shared.Resources;
using Xunit;

namespace Schemata.Resource.Foundation.Tests;

public class HandledResponseShould
{
    private readonly Student _entity = new() { Name = "s1", CanonicalName = "students/s1" };

    [Fact]
    public async Task Create_Request_Advisor_Handles_Through_The_Shared_Carrier() {
        var handled = new CreateResultBase<Student> { Detail = new() { CanonicalName = "students/new" } };
        var mutation = ResourceMutationMock.Create<Student>();
        var advisor = new Mock<IResourceCreateRequestAdvisor<Student, Student, Student>>();
        advisor.SetupGet(value => value.Order).Returns(0);
        advisor.Setup(value => value.AdviseAsync(
                          It.IsAny<AdviceContext>(),
                          It.IsAny<Student>(),
                          It.IsAny<ResourceRequestContainer<Student>>(),
                          It.IsAny<ClaimsPrincipal?>(),
                          It.IsAny<HandledResponse<CreateResultBase<Student>>>(),
                          It.IsAny<CancellationToken>()))
               .Returns((AdviceContext _,
                         Student _,
                         ResourceRequestContainer<Student> _,
                         ClaimsPrincipal? _,
                         HandledResponse<CreateResultBase<Student>> carrier,
                         CancellationToken _) => {
                   ((IHandledResponse<CreateResultBase<Student>>)carrier).SetResponse(handled);
                   return Task.FromResult(AdviseResult.Handle);
               });
        using var services = Services(mutation.Object, advisor.Object);
        var advice  = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, Mock.Of<IRepository<Student>>(MockBehavior.Strict), Mock.Of<ISimpleMapper>());

        var result = await handler.CreateAsync(new() { Name = "new" }, null, advice, CancellationToken.None);

        Assert.Same(handled, result);
        mutation.Verify(value => value.CreateAsync(
                            It.IsAny<Student>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Create_Request_Advisor_Block_Prevents_The_Mutation() {
        var mutation = ResourceMutationMock.Create<Student>();
        var advisor = new Mock<IResourceCreateRequestAdvisor<Student, Student, Student>>();
        advisor.SetupGet(value => value.Order).Returns(0);
        advisor.Setup(value => value.AdviseAsync(
                          It.IsAny<AdviceContext>(),
                          It.IsAny<Student>(),
                          It.IsAny<ResourceRequestContainer<Student>>(),
                          It.IsAny<ClaimsPrincipal?>(),
                          It.IsAny<HandledResponse<CreateResultBase<Student>>>(),
                          It.IsAny<CancellationToken>()))
               .ReturnsAsync(AdviseResult.Block);
        using var services = Services(mutation.Object, advisor.Object);
        var advice  = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, Mock.Of<IRepository<Student>>(MockBehavior.Strict), Mock.Of<ISimpleMapper>());

        await Assert.ThrowsAsync<NotFoundException>(
            () => handler.CreateAsync(new() { Name = "new" }, null, advice, CancellationToken.None));

        mutation.Verify(value => value.CreateAsync(
                            It.IsAny<Student>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Update_Advisor_Handles_Through_The_Shared_Carrier() {
        var handled = new UpdateResultBase<Student> { Detail = _entity };
        var mutation = ResourceMutationMock.Create<Student>();
        var advisor = new Mock<IResourceUpdateAdvisor<Student, Student, Student>>();
        advisor.SetupGet(value => value.Order).Returns(0);
        advisor.Setup(value => value.AdviseAsync(
                          It.IsAny<AdviceContext>(),
                          It.IsAny<Student>(),
                          It.IsAny<Student>(),
                          It.IsAny<ClaimsPrincipal?>(),
                          It.IsAny<HandledResponse<UpdateResultBase<Student>>>(),
                          It.IsAny<CancellationToken>()))
               .Returns((AdviceContext _,
                         Student _,
                         Student _,
                         ClaimsPrincipal? _,
                         HandledResponse<UpdateResultBase<Student>> carrier,
                         CancellationToken _) => {
                   ((IHandledResponse<UpdateResultBase<Student>>)carrier).SetResponse(handled);
                   return Task.FromResult(AdviseResult.Handle);
               });
        using var services = Services(mutation.Object, update: advisor.Object);
        var advice  = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, LoadedRepository().Repository.Object, Mock.Of<ISimpleMapper>());

        var result = await handler.UpdateAsync("students/s1", new() { FullName = "Renamed" }, null, advice, CancellationToken.None);

        Assert.Same(handled, result);
        mutation.Verify(value => value.UpdateAsync(
                            It.IsAny<Student>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(),
                            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Update_Request_Advisor_Continue_Reaches_The_Mutation() {
        var mutation = ResourceMutationMock.Create<Student>();
        var advisor = new Mock<IResourceUpdateRequestAdvisor<Student, Student, Student>>();
        advisor.SetupGet(value => value.Order).Returns(0);
        advisor.Setup(value => value.AdviseAsync(
                          It.IsAny<AdviceContext>(),
                          It.IsAny<Student>(),
                          It.IsAny<ResourceRequestContainer<Student>>(),
                          It.IsAny<ClaimsPrincipal?>(),
                          It.IsAny<HandledResponse<UpdateResultBase<Student>>>(),
                          It.IsAny<CancellationToken>()))
               .ReturnsAsync(AdviseResult.Continue);
        var mapper = new Mock<ISimpleMapper>();
        mapper.Setup(value => value.Map<Student, Student>(_entity)).Returns(_entity);
        using var services = Services(mutation.Object, updateRequest: advisor.Object);
        var advice  = new AdviceContext(services);
        var (repository, unit) = LoadedRepository();
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, repository.Object, mapper.Object);

        var result = await handler.UpdateAsync("students/s1", new() { FullName = "Renamed" }, null, advice, CancellationToken.None);

        Assert.Same(_entity, result.Detail);
        mutation.Verify(value => value.UpdateAsync(_entity, unit.Object, Operations.Update, CancellationToken.None), Times.Once);
        unit.Verify(value => value.CommitAsync(CancellationToken.None), Times.Once);
    }


    [Fact]
    public async Task Update_Missing_Resource_Projects_A_Handled_Create_Response() {
        var detail  = new Student { CanonicalName = "students/missing" };
        var handled = new CreateResultBase<Student> { Detail = detail };
        var create = new Mock<IResourceCreateRequestAdvisor<Student, Student, Student>>();
        create.SetupGet(value => value.Order).Returns(0);
        create.Setup(value => value.AdviseAsync(
                         It.IsAny<AdviceContext>(),
                         It.IsAny<Student>(),
                         It.IsAny<ResourceRequestContainer<Student>>(),
                         It.IsAny<ClaimsPrincipal?>(),
                         It.IsAny<HandledResponse<CreateResultBase<Student>>>(),
                         It.IsAny<CancellationToken>()))
              .Returns((AdviceContext _,
                        Student _,
                        ResourceRequestContainer<Student> _,
                        ClaimsPrincipal? _,
                        HandledResponse<CreateResultBase<Student>> carrier,
                        CancellationToken _) => {
                  carrier.SetResponse(handled);
                  return Task.FromResult(AdviseResult.Handle);
              });
        var update = new Mock<IResourceUpdateRequestAdvisor<Student, Student, Student>>();
        update.SetupGet(value => value.Order).Returns(0);
        update.Setup(value => value.AdviseAsync(
                         It.IsAny<AdviceContext>(),
                         It.IsAny<Student>(),
                         It.IsAny<ResourceRequestContainer<Student>>(),
                         It.IsAny<ClaimsPrincipal?>(),
                         It.IsAny<HandledResponse<UpdateResultBase<Student>>>(),
                         It.IsAny<CancellationToken>()))
              .ReturnsAsync(AdviseResult.Continue);
        var mutation = ResourceMutationMock.Create<Student>();
        using var services = Services(mutation.Object, create.Object, update.Object);
        var advice  = new AdviceContext(services);
        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            services, MissingRepository(), Mock.Of<ISimpleMapper>());

        var result = await handler.UpdateAsync(
            "students/missing", new() { Name = "missing", AllowMissing = true }, null, advice, CancellationToken.None);

        Assert.Same(detail, result.Detail);
        mutation.Verify(value => value.CreateAsync(
                            It.IsAny<Student>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static ServiceProvider Services(
        IResourceMutation<Student>                             mutation,
        IResourceCreateRequestAdvisor<Student, Student, Student>? createRequest  = null,
        IResourceUpdateRequestAdvisor<Student, Student, Student>? updateRequest  = null,
        IResourceUpdateAdvisor<Student, Student, Student>?        update         = null
    ) {
        var services = new ServiceCollection();
        services.AddSingleton(mutation);
        if (createRequest is not null) services.AddSingleton(createRequest);
        if (updateRequest is not null) services.AddSingleton(updateRequest);
        if (update is not null) services.AddSingleton(update);
        return services.BuildServiceProvider();
    }

    private static IRepository<Student> MissingRepository() {
        var repository = new Mock<IRepository<Student>>();
        repository.Setup(value => value.SingleOrDefaultAsync(
                              It.IsAny<Func<IQueryable<Student>, IQueryable<Student>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<Student?>((Student?)null));
        return repository.Object;
    }

    private (Mock<IRepository<Student>> Repository, Mock<IUnitOfWork> Unit) LoadedRepository() {
        var unit       = UnitOfWorkMock.Create();
        var repository = UnitOfWorkMock.Repository<Student>(unit);
        repository.Setup(value => value.SingleOrDefaultAsync(
                              It.IsAny<Func<IQueryable<Student>, IQueryable<Student>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<Student?>(_entity));
        return (repository, unit);
    }
}
