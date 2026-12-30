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
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Resource.Foundation.Handlers;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

public class HandledResponseShould
{
    [Fact]
    public async Task Method_Request_Advisor_Handle_Returns_The_Written_Response() {
        var handled = new MethodResponse { CanonicalName = "methodEntities/handled" };
        var handler = new MethodHandler();
        var advisor = new Mock<IResourceMethodRequestAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        advisor.SetupGet(value => value.Order).Returns(0);
        advisor.Setup(value => value.AdviseAsync(
                          It.IsAny<AdviceContext>(),
                          It.IsAny<ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse>>(),
                          It.IsAny<ResourceRequestContainer<MethodEntity>>(),
                          It.IsAny<CancellationToken>()))
               .Returns((AdviceContext _,
                         ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse> execution,
                         ResourceRequestContainer<MethodEntity> _,
                         CancellationToken _) => {
                   ((IHandledResponse<MethodResponse>)execution).SetResponse(handled);
                   return Task.FromResult(AdviseResult.Handle);
               });
        using var services = MethodServices(handler, advisor.Object);
        var operation = services.GetRequiredService<ResourceMethodOperationHandler<MethodEntity, MethodRequest, MethodResponse>>();

        var response = await operation.InvokeAsync("batchArchive", null, new MethodRequest(), null, default);

        Assert.Same(handled, response);
        Assert.Equal(0, handler.Invocations);
    }

    [Fact]
    public async Task Method_Request_Advisor_Block_Prevents_Dispatch() {
        var handler = new MethodHandler();
        var advisor = new Mock<IResourceMethodRequestAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        advisor.SetupGet(value => value.Order).Returns(0);
        advisor.Setup(value => value.AdviseAsync(
                          It.IsAny<AdviceContext>(),
                          It.IsAny<ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse>>(),
                          It.IsAny<ResourceRequestContainer<MethodEntity>>(),
                          It.IsAny<CancellationToken>()))
               .ReturnsAsync(AdviseResult.Block);
        using var services = MethodServices(handler, advisor.Object);
        var operation = services.GetRequiredService<ResourceMethodOperationHandler<MethodEntity, MethodRequest, MethodResponse>>();

        await Assert.ThrowsAsync<NotFoundException>(
            () => operation.InvokeAsync("batchArchive", null, new MethodRequest(), null, default));

        Assert.Equal(0, handler.Invocations);
    }

    [Fact]
    public async Task Method_Request_Advisor_Continue_Runs_Dispatch() {
        var handler = new MethodHandler();
        var advisor = new Mock<IResourceMethodRequestAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        advisor.SetupGet(value => value.Order).Returns(0);
        advisor.Setup(value => value.AdviseAsync(
                          It.IsAny<AdviceContext>(),
                          It.IsAny<ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse>>(),
                          It.IsAny<ResourceRequestContainer<MethodEntity>>(),
                          It.IsAny<CancellationToken>()))
               .ReturnsAsync(AdviseResult.Continue);
        using var services = MethodServices(handler, advisor.Object);
        var operation = services.GetRequiredService<ResourceMethodOperationHandler<MethodEntity, MethodRequest, MethodResponse>>();

        var response = await operation.InvokeAsync("batchArchive", null, new MethodRequest(), null, default);

        Assert.Same(handler.Response, response);
        Assert.Equal(1, handler.Invocations);
    }

    [Fact]
    public async Task Instance_Method_Stages_Share_One_Carrier() {
        ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse>? requestStage = null;
        ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse>? methodStage  = null;
        var request = new Mock<IResourceMethodRequestAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        request.SetupGet(value => value.Order).Returns(0);
        request.Setup(value => value.AdviseAsync(
                          It.IsAny<AdviceContext>(),
                          It.IsAny<ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse>>(),
                          It.IsAny<ResourceRequestContainer<MethodEntity>>(),
                          It.IsAny<CancellationToken>()))
               .Callback((AdviceContext _,
                          ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse> execution,
                          ResourceRequestContainer<MethodEntity> _,
                          CancellationToken _) => requestStage = execution)
               .ReturnsAsync(AdviseResult.Continue);
        var method = new Mock<IResourceMethodAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        method.SetupGet(value => value.Order).Returns(0);
        method.Setup(value => value.AdviseAsync(
                         It.IsAny<AdviceContext>(),
                         It.IsAny<ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse>>(),
                         It.IsAny<CancellationToken>()))
              .Callback((AdviceContext _,
                         ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse> execution,
                         CancellationToken _) => methodStage = execution)
              .ReturnsAsync(AdviseResult.Continue);
        var entity = new MethodEntity { CanonicalName = "methodEntities/one" };
        var repository = new Mock<IRepository<MethodEntity>>();
        repository.Setup(value => value.SingleOrDefaultAsync(
                              It.IsAny<Func<IQueryable<MethodEntity>, IQueryable<MethodEntity>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<MethodEntity?>(entity));
        using var services = MethodServices(new MethodHandler(), request.Object, method.Object, repository.Object);
        var operation = services.GetRequiredService<ResourceMethodOperationHandler<MethodEntity, MethodRequest, MethodResponse>>();

        await operation.InvokeAsync("archive", "methodEntities/one", new MethodRequest(), null, default);

        Assert.NotNull(requestStage);
        Assert.Same(requestStage, methodStage);
    }

    private static ServiceProvider MethodServices(
        MethodHandler                                                     handler,
        IResourceMethodRequestAdvisor<MethodEntity, MethodRequest, MethodResponse>? requestAdvisor = null,
        IResourceMethodAdvisor<MethodEntity, MethodRequest, MethodResponse>?        methodAdvisor  = null,
        IRepository<MethodEntity>?                                                 repository     = null
    ) {
        var services = new ServiceCollection();
        services.AddSingleton(repository ?? Mock.Of<IRepository<MethodEntity>>(MockBehavior.Strict));
        services.AddSingleton(Registry());
        services.AddDispatch();
        services.AddKeyedSingleton<IRequestHandler<MethodRequest, MethodResponse>>((typeof(MethodEntity), "archive"), handler);
        services.AddKeyedSingleton<IRequestHandler<MethodRequest, MethodResponse>>((typeof(MethodEntity), "batchArchive"), handler);
        services.AddSingleton(provider => new ResourceMethodOperationHandler<MethodEntity, MethodRequest, MethodResponse>(
            provider.GetRequiredService<IRepository<MethodEntity>>(), provider, provider.GetRequiredService<IRequestDispatcher>()));
        services.AddSingleton<
            IRequestHandler<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>,
            ResourceMethodDispatchHandler<MethodEntity, MethodRequest, MethodResponse>>();
        if (requestAdvisor is not null) services.AddSingleton(requestAdvisor);
        if (methodAdvisor is not null) services.AddSingleton(methodAdvisor);
        return services.BuildServiceProvider();
    }

    private static ResourceRegistry Registry() {
        var registry = new ResourceRegistry();
        registry.Add(new ResourceAttribute(typeof(MethodEntity)), [
            new ResourceMethodAttribute("archive", typeof(MethodHandler)),
            new ResourceMethodAttribute("batchArchive", typeof(MethodHandler), ResourceMethodScope.Collection),
        ]);
        return registry;
    }

    [CanonicalName("methodEntities/{methodEntity}")]
    public sealed class MethodEntity : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    public sealed class MethodRequest : ICanonicalName, ICommand<MethodResponse>, IRequestPrincipal
    {
        public string?          Name          { get; set; }
        public string?          CanonicalName { get; set; }
        public ClaimsPrincipal? Principal     { get; set; }
    }

    public sealed class MethodResponse : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed class MethodHandler : IRequestHandler<MethodRequest, MethodResponse>
    {
        public int Invocations { get; private set; }

        public MethodResponse Response { get; } = new();

        public Task<MethodResponse> HandleAsync(MethodRequest request, AdviceContext context, CancellationToken ct = default) {
            Invocations++;
            return Task.FromResult(Response);
        }
    }
}
