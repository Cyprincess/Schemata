using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Resource.Skeleton;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Xunit;
using TestEntity = Schemata.Resource.Foundation.Integration.Tests.ResourceRequestPipelineAdvisorShould.Entity;
using TestRequest = Schemata.Resource.Foundation.Integration.Tests.ResourceRequestPipelineAdvisorShould.Request;
using TestDetail = Schemata.Resource.Foundation.Integration.Tests.ResourceRequestPipelineAdvisorShould.Detail;

namespace Schemata.Resource.Foundation.Integration.Tests;

/// <summary>
///     One dispatch constructs one <see cref="AdviceContext" /> and hands that same instance to the
///     request pipeline advisor, the handler, and the resource advisor stages.
/// </summary>
public class ResourceAdviceContextShould
{
    [Fact]
    public async Task Dispatch_PassesOneContext_ToThePipelineAdvisor_TheHandler_AndResourceAdvisors() {
        var pipeline = new CapturingPipelineAdvisor();
        var resource = new CapturingResourceAdvisor();
        AdviceContext? handlerContext = null;
        using var services = BuildServices(pipeline, resource, context => handlerContext = context);
        var dispatcher = services.GetRequiredService<IRequestDispatcher>();

        await dispatcher.SendAsync<CreateResourceRequest<TestEntity, TestRequest, TestDetail>, CreateResultBase<TestDetail>>(
            new(new() { DisplayName = "created" }, null), CancellationToken.None);

        Assert.NotNull(pipeline.Context);
        Assert.Same(pipeline.Context, handlerContext);
        Assert.Same(handlerContext, resource.Context);
    }

    [Fact]
    public async Task ParallelDispatches_RunOnDistinctContexts() {
        var pipeline = new ConcurrentCapturingPipelineAdvisor();
        var resource = new CapturingResourceAdvisor();
        using var services = BuildServices(pipeline, resource);
        var dispatcher = services.GetRequiredService<IRequestDispatcher>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        await Task.WhenAll(
            dispatcher.SendAsync<CreateResourceRequest<TestEntity, TestRequest, TestDetail>, CreateResultBase<TestDetail>>(
                new(new() { DisplayName = "first" }, null), deadline.Token),
            dispatcher.SendAsync<CreateResourceRequest<TestEntity, TestRequest, TestDetail>, CreateResultBase<TestDetail>>(
                new(new() { DisplayName = "second" }, null), deadline.Token));

        Assert.Equal(2, pipeline.Contexts.Count);
        Assert.Equal(2, resource.Contexts.Count);
        Assert.NotSame(pipeline.Contexts["first"], pipeline.Contexts["second"]);
        Assert.Same(pipeline.Contexts["first"], resource.Contexts["first"]);
        Assert.Same(pipeline.Contexts["second"], resource.Contexts["second"]);
    }

    private static ServiceProvider BuildServices(
        IRequestPipelineAdvisor<CreateResourceRequest<TestEntity, TestRequest, TestDetail>, CreateResultBase<TestDetail>> pipeline,
        IResourceCreateRequestAdvisor<TestEntity, TestRequest, TestDetail> resource,
        Action<AdviceContext>? observe = null
    ) {
        var (repository, mapper) = ResourceRequestPipelineAdvisorShould.CreateDoubles();
        return ResourceRequestPipelineAdvisorShould.BuildServices(repository.Object, mapper.Object, services => {
            services.AddSingleton(resource);
            services.AddSingleton(pipeline);
            if (observe is null) return;

            var handler = services.Single(descriptor => descriptor.ServiceType
                == typeof(IRequestHandler<CreateResourceRequest<TestEntity, TestRequest, TestDetail>, CreateResultBase<TestDetail>>)
                && Equals(descriptor.ServiceKey, ResourceConstants.Handlers.Default));
            services.Remove(handler);
            services.AddKeyedScoped<IRequestHandler<CreateResourceRequest<TestEntity, TestRequest, TestDetail>, CreateResultBase<TestDetail>>>(
                ResourceConstants.Handlers.Default, (provider, _) => new ContextCapturingHandler(
                    (IRequestHandler<CreateResourceRequest<TestEntity, TestRequest, TestDetail>, CreateResultBase<TestDetail>>)
                    ActivatorUtilities.CreateInstance(provider, handler.KeyedImplementationType!), observe));
        });
    }

    private sealed class ContextCapturingHandler(
        IRequestHandler<CreateResourceRequest<TestEntity, TestRequest, TestDetail>, CreateResultBase<TestDetail>> inner,
        Action<AdviceContext> observe
    ) : IRequestHandler<CreateResourceRequest<TestEntity, TestRequest, TestDetail>, CreateResultBase<TestDetail>>
    {

        public Task<CreateResultBase<TestDetail>> HandleAsync(
            CreateResourceRequest<TestEntity, TestRequest, TestDetail> request,
            AdviceContext                                              context,
            CancellationToken                                          ct = default
        ) {
            observe(context);
            return inner.HandleAsync(request, context, ct);
        }
    }

    private sealed class CapturingPipelineAdvisor : IRequestPipelineAdvisor<CreateResourceRequest<TestEntity, TestRequest, TestDetail>, CreateResultBase<TestDetail>>
    {
        public AdviceContext? Context { get; private set; }

        public int Order => 0;

        public Task<CreateResultBase<TestDetail>> AdviseAsync(
            AdviceContext                                        ctx,
            CreateResourceRequest<TestEntity, TestRequest, TestDetail>       request,
            RequestHandlerContinuation<CreateResultBase<TestDetail>> next,
            CancellationToken                                    ct = default
        ) {
            Context = ctx;

            return next(ct);
        }
    }

    private sealed class ConcurrentCapturingPipelineAdvisor : IRequestPipelineAdvisor<CreateResourceRequest<TestEntity, TestRequest, TestDetail>, CreateResultBase<TestDetail>>
    {
        private readonly TaskCompletionSource _overlap = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _entered;

        public ConcurrentDictionary<string, AdviceContext> Contexts { get; } = new(StringComparer.Ordinal);
        public int Order => 0;

        public async Task<CreateResultBase<TestDetail>> AdviseAsync(
            AdviceContext                                        ctx,
            CreateResourceRequest<TestEntity, TestRequest, TestDetail>       request,
            RequestHandlerContinuation<CreateResultBase<TestDetail>> next,
            CancellationToken                                    ct = default
        ) {
            Contexts[request.Request.DisplayName!] = ctx;
            if (Interlocked.Increment(ref _entered) == 2) _overlap.SetResult();
            await _overlap.Task.WaitAsync(ct);
            return await next(ct);
        }
    }

    private sealed class CapturingResourceAdvisor : IResourceCreateRequestAdvisor<TestEntity, TestRequest, TestDetail>
    {
        public ConcurrentDictionary<string, AdviceContext> Contexts { get; } = new(StringComparer.Ordinal);
        public AdviceContext? Context => Contexts.GetValueOrDefault("created");

        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext                             ctx,
            TestRequest                                   request,
            ResourceRequestContainer<TestEntity>          container,
            ClaimsPrincipal?                          principal,
            HandledResponse<CreateResultBase<TestDetail>> output,
            CancellationToken                         ct = default
        ) {
            Contexts[request.DisplayName!] = ctx;
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
