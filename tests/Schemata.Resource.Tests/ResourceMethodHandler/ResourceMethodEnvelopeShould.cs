using Schemata.Core.Building;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Caching.Skeleton;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Messaging.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Messaging.Skeleton.Advisors;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Resource.Foundation;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Foundation.Handlers;
using Schemata.Resource.Tests.Fixtures;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Resource.Tests.ResourceMethodHandler;

public class ResourceMethodEnvelopeShould
{
    private static readonly Guid Timestamp = Guid.Parse("0f8fad5b-d9cb-469f-a666-085b969149fb");

    private static string WeakTag(Guid timestamp) {
        return $"W/\"{
            Convert.ToBase64String(timestamp.ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_')
        }\"";
    }

    private static string Hash(MethodRequest request) {
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
    }

    private static byte[] Done(string hash, MethodResponse payload) {
        return JsonSerializer.SerializeToUtf8Bytes(new { Kind = "DONE", Hash = hash, Payload = payload });
    }

    [Fact]
    public async Task Envelope_Dispatch_Reaches_The_Method_Handler_Once() {
        var handler    = new MethodHandler();
        var request    = new MethodRequest();
        var principal  = new ClaimsPrincipal(new ClaimsIdentity());
        using var services = BuildServices(handler: handler);

        var response = await DispatchAsync(services, "batchArchive", null, request, principal, "tenants/t1");

        Assert.Same(handler.Response, response);
        Assert.Equal(1, handler.Invocations);
        Assert.Same(request, handler.Request);
        Assert.Same(principal, handler.Request!.Principal);
    }

    [Fact]
    public async Task Wrap_Advisor_Reads_Verb_Name_And_Entity_From_The_Envelope() {
        var wrap       = new RecordingEnvelopeAdvisor();
        var handler    = new MethodHandler();
        using var services = BuildServices(repository: LoadedRepository().Object, handler: handler, configure: services => {
            services.AddSingleton<IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>>(wrap);
        });

        await DispatchAsync(services, "archive", "tenants/t1/hosts/e1", new() { CanonicalName = "tenants/t1/hosts/payload" }, null);

        var observed = Assert.Single(wrap.Observed);
        Assert.Equal("archive", observed.Verb);
        Assert.Equal("tenants/t1/hosts/e1", observed.Name);
        Assert.Equal(typeof(MethodEntity), observed.Entity);
        Assert.Equal(1, handler.Invocations);
    }

    [Fact]
    public async Task Instance_Name_Routes_The_Envelope_To_Entity_Loading() {
        var entity  = new MethodEntity { Name = "e1", CanonicalName = "tenants/t1/hosts/e1" };
        var handler = new MethodHandler();
        var entityAdvisor = new RecordingMethodEntityAdvisor();
        var repository = new Mock<IRepository<MethodEntity>>();
        repository.Setup(r => r.SingleOrDefaultAsync(
                       It.IsAny<Func<IQueryable<MethodEntity>, IQueryable<MethodEntity>>>(),
                       It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<MethodEntity?>(entity));
        using var services = BuildServices(repository: repository.Object, handler: handler, configure: services => {
            services.AddSingleton<IResourceMethodAdvisor<MethodEntity, MethodRequest, MethodResponse>>(entityAdvisor);
        });

        var response = await DispatchAsync(services, "archive", "tenants/t1/hosts/e1", new(), null);

        Assert.Same(handler.Response, response);
        Assert.Same(entity, entityAdvisor.Entity);
        Assert.Equal(1, handler.Invocations);
    }

    [Fact]
    public async Task Method_Response_Wrap_Derives_Parent_And_Sets_Weak_ETag() {
        var handler = new MethodHandler {
            Response = new() { CanonicalName = "tenants/t1/hosts/h1", Timestamp = Timestamp },
        };
        using var services = BuildServices(handler: handler, configure: services => {
            services.AddSingleton<IEntityTagProvider, DefaultEntityTagProvider>();
            services.AddSingleton<
                IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>,
                ResourceMethodResponsePipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        });

        var response = await DispatchAsync(services, "batchArchive", null, new(), null, "tenants/t1");

        Assert.Equal("tenants/t1", response.Parent);
        Assert.Equal(WeakTag(Timestamp), response.EntityTag);
    }

    [Fact]
    public async Task Method_Idempotency_Replays_A_Finalized_Response_Without_Running_The_Handler() {
        var request = new MethodRequest { RequestId = "req-1" };
        var cached  = new MethodResponse { CanonicalName = "tenants/t1/hosts/h9" };
        var handler = new MethodHandler();
        var cache   = new Mock<ICacheProvider>();
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(Done(Hash(request), cached));
        using var services = BuildServices(handler: handler, configure: services => {
            services.AddSingleton(cache.Object);
            services.AddSingleton<
                IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>,
                ResourceMethodIdempotencyPipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        });

        var response = await DispatchAsync(services, "archive", "tenants/t1/hosts/e1", request, null);

        Assert.Equal("tenants/t1/hosts/h9", response.CanonicalName);
        Assert.Equal(0, handler.Invocations);
        cache.Verify(c => c.TryAddAsync(
                         It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                         It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Method_Idempotency_Reserves_With_Verb_And_Target_Then_Commits_The_Produced_Response() {
        var request = new MethodRequest { RequestId = "req-1" };
        var handler = new MethodHandler {
            Response = new() { CanonicalName = "tenants/t1/hosts/h1", Timestamp = Timestamp },
        };
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<byte[]>();
        var replaced = new List<byte[]>();
        // The wrap hashes the wire payload before the pipeline stamps the route target onto it.
        var expectedHash = Hash(request);
        var cache    = StatefulCache(store, reserved, replaced);
        using var services = BuildServices(repository: LoadedRepository().Object, handler: handler, configure: services => {
            services.AddSingleton(cache.Object);
            services.AddSingleton<
                IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>,
                ResourceMethodIdempotencyPipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        });

        var response = await DispatchAsync(services, "archive", "tenants/t1/hosts/e1", request, null);

        Assert.Same(handler.Response, response);

        var pending = Assert.Single(reserved);
        var record  = JsonDocument.Parse(pending).RootElement;
        Assert.Equal("archive", record.GetProperty("Operation").GetString());
        Assert.Equal("tenants/t1/hosts/e1", record.GetProperty("CanonicalName").GetString());

        var done = Assert.Single(replaced);
        var envelope = JsonDocument.Parse(done).RootElement;
        Assert.Equal("DONE", envelope.GetProperty("Kind").GetString());
        Assert.Equal(expectedHash, envelope.GetProperty("Hash").GetString());
        Assert.Equal("tenants/t1/hosts/h1", envelope.GetProperty("Payload").GetProperty("CanonicalName").GetString());
    }

    [Fact]
    public async Task Method_Idempotency_WithNormalReturn_FinalizesTheResponse() {
        var request = new MethodRequest { RequestId = "req-1" };
        var handler = new SilentMethodHandler();
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<byte[]>();
        var replaced = new List<byte[]>();
        var cache    = StatefulCache(store, reserved, replaced);
        using var services = BuildServices(repository: LoadedRepository().Object, handler: handler, configure: services => {
            services.AddSingleton(cache.Object);
            services.AddSingleton<
                IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>,
                ResourceMethodIdempotencyPipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        });

        var response = await DispatchAsync(services, "archive", "tenants/t1/hosts/e1", request, null);

        Assert.Same(handler.Response, response);
        Assert.Equal("DONE", JsonDocument.Parse(Assert.Single(replaced)).RootElement.GetProperty("Kind").GetString());
        cache.Verify(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Method_Idempotency_WithAnUnreportedFailure_KeepsTheReservationPending() {
        var request = new MethodRequest { RequestId = "req-1" };
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<byte[]>();
        var replaced = new List<byte[]>();
        var cache    = StatefulCache(store, reserved, replaced);
        using var services = BuildServices(repository: LoadedRepository().Object, handler: new FailingMethodHandler(), configure: services => {
            services.AddSingleton(cache.Object);
            services.AddSingleton<
                IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>,
                ResourceMethodIdempotencyPipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => DispatchAsync(services, "archive", "tenants/t1/hosts/e1", request, null));

        // The failure carries no completion evidence: the reservation stays pending so a retry
        // inside the retention window cannot repeat the dispatch.
        var pending = Assert.Single(reserved);
        Assert.Equal("PENDING", JsonDocument.Parse(pending).RootElement.GetProperty("Kind").GetString());
        Assert.Empty(replaced);
        cache.Verify(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Nested_And_Replayed_Dispatches_Preserve_Execution_Evidence() {
        var failingRequest = new MethodRequest { RequestId = "failing" };
        var failing = new ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>(
            "batchArchive", null, failingRequest, null, Parent: "tenants/t1");
        var handler = new NestedMethodHandler(failingRequest, failing);
        var outer = new ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>(
            "batchArchive", null, new() { RequestId = "outer" }, null, Parent: "tenants/t1");
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<byte[]>();
        var replaced = new List<byte[]>();
        var cache    = StatefulCache(store, reserved, replaced);
        var observer = new ExecutionObservingEnvelopeAdvisor();
        using var services = BuildServices(handler: handler, configure: services => {
            services.Configure<SchemataResourceOptions>(options => options.IdempotencyPendingWait = TimeSpan.Zero);
            services.AddSingleton(cache.Object);
            services.AddSingleton<
                IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>,
                ResourceMethodIdempotencyPipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
            services.AddSingleton<
                IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>>(observer);
        });
        var dispatcher = new InProcessRequestDispatcher(services);

        var firstResponse = await dispatcher.SendAsync<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>(
            outer, CancellationToken.None);

        Assert.Equal(ResourceDispatchOutcome.Committed, observer.Observed[outer]!.Outcome);
        Assert.Equal(ResourceDispatchOutcome.Reached, observer.Observed[failing]!.Outcome);
        Assert.IsType<InvalidOperationException>(handler.NestedFailure);
        Assert.Equal(2, handler.InvocationCount);

        await Assert.ThrowsAsync<AbortedException>(
            () => dispatcher.SendAsync<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>(
                failing, CancellationToken.None));
        Assert.Equal(2, handler.InvocationCount);

        var replayedResponse = await dispatcher.SendAsync<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>(
            outer, CancellationToken.None);

        Assert.Equal(firstResponse.CanonicalName, replayedResponse.CanonicalName);
        Assert.Equal(2, handler.InvocationCount);
        Assert.Single(replaced);
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shared_Business_Dto_Keeps_Nested_And_Concurrent_Reservations_Independent(bool nested) {
        var request = new MethodRequest { RequestId = "shared" };
        var cache = StatefulCache([], [], []);
        var firstValidating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new Mock<IRequestHandler<MethodRequest, MethodResponse>>();
        var failure = new InvalidOperationException("handler failed after reaching its write boundary");
        handler.SetupSequence(h => h.HandleAsync(request, It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(new MethodResponse { CanonicalName = "tenants/second/hosts/written" })
               .ThrowsAsync(failure);
        var inner = new Mock<IRequestPipelineAdvisor<MethodRequest, MethodResponse>>();
        var validations = 0;
        inner.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), request,
                 It.IsAny<RequestHandlerContinuation<MethodResponse>>(), It.IsAny<CancellationToken>()))
             .Returns(async (AdviceContext ctx, MethodRequest dto, RequestHandlerContinuation<MethodResponse> next, CancellationToken ct) => {
                 if (Interlocked.Increment(ref validations) == 1) {
                    if (nested) {
                        await Call(ctx.ServiceProvider, "tenants/second");
                    } else {
                         firstValidating.SetResult();
                         await resumeFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                     }
                 }
                 return await next(ct);
             });

        using var services = BuildRegisteredCollectionMethod(handler.Object, cache.Object, inner.Object);
        var first = Call(services, "tenants/first");
        if (!nested) {
            await firstValidating.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try {
                Assert.Equal("tenants/second/hosts/written", (await Call(services, "tenants/second")).CanonicalName);
            } finally {
                resumeFirst.SetResult();
            }
        }

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => first));
        await Assert.ThrowsAsync<AbortedException>(() => Call(services, "tenants/first"));
        Assert.Equal("tenants/second/hosts/written", (await Call(services, "tenants/second")).CanonicalName);
        handler.Verify(h => h.HandleAsync(request, It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

        Task<MethodResponse> Call(IServiceProvider provider, string parent) =>
            DispatchAsync(provider, "batchArchive", null, request, null, parent);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Method_Reply_Lost_After_Handler_Return_Does_Not_Repeat_The_Write() {
        var cache = StatefulCache([], [], []);
        var handler = new MethodHandler();
        var loseReply = new Mock<IRequestPipelineAdvisor<MethodRequest, MethodResponse>>();
        loseReply.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<MethodRequest>(),
                     It.IsAny<RequestHandlerContinuation<MethodResponse>>(), It.IsAny<CancellationToken>()))
                 .Returns(async (AdviceContext ctx, MethodRequest dto, RequestHandlerContinuation<MethodResponse> next, CancellationToken ct) => {
                     await next(ct);
                     throw new TimeoutException("reply lost");
                 });
        using var services = BuildRegisteredCollectionMethod(handler, cache.Object, loseReply.Object);

        Task<MethodResponse> Call() => DispatchAsync(services, "batchArchive", null, new() { RequestId = "lost" }, null, "tenants/t1");
        await Assert.ThrowsAsync<TimeoutException>(Call);
        await Assert.ThrowsAsync<AbortedException>(Call);
        Assert.Equal(1, handler.Invocations);
    }

    [Fact]
    public async Task Method_Idempotency_Releases_Reservation_When_Validation_Rejects_Before_Handler() {
        var request = new MethodRequest { RequestId = "req-invalid" };
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<byte[]>();
        var replaced = new List<byte[]>();
        var cache    = StatefulCache(store, reserved, replaced);
        cache.Setup(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(true);
        var handler  = new MethodHandler();
        var validator = new Mock<IRequestPipelineAdvisor<MethodRequest, MethodResponse>>();
        validator.SetupGet(v => v.Order).Returns(0);
        validator.Setup(v => v.AdviseAsync(
                            It.IsAny<AdviceContext>(), It.IsAny<MethodRequest>(),
                            It.IsAny<RequestHandlerContinuation<MethodResponse>>(), It.IsAny<CancellationToken>()))
                 .ThrowsAsync(new ValidationException([new() { Field = "name", Description = "invalid" }]));
        using var services = BuildServices(repository: LoadedRepository().Object, handler: handler, configure: services => {
            services.AddSingleton(cache.Object);
            services.AddSingleton(validator.Object);
            services.AddSingleton<
                IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>,
                ResourceMethodIdempotencyPipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        });

        await Assert.ThrowsAsync<ValidationException>(
            () => DispatchAsync(services, "archive", "tenants/t1/hosts/e1", request, null));

        Assert.Equal(0, handler.Invocations);
        cache.Verify(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Keyed_Dispatcher_Marks_Reached_After_Inner_Validation_With_Isolated_AdviceContext() {
        var outerRequest = new MethodRequest { RequestId = "req-keyed" };
        var events       = new List<string>();
        AdviceContext? outerContext = null;
        AdviceContext? innerContext = null;
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<byte[]>();
        var replaced = new List<byte[]>();
        var cache    = StatefulCache(store, reserved, replaced);
        cache.Setup(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(true);

        var outerProbe = new Mock<IResourceMethodRequestAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        outerProbe.SetupGet(a => a.Order).Returns(0);
        outerProbe.Setup(a => a.AdviseAsync(
                             It.IsAny<AdviceContext>(),
                             It.IsAny<ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse>>(),
                             It.IsAny<ResourceRequestContainer<MethodEntity>>(),
                             It.IsAny<CancellationToken>()))
                  .Callback((AdviceContext ctx, ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse> _,
                             ResourceRequestContainer<MethodEntity> _, CancellationToken _) => outerContext = ctx)
                  .ReturnsAsync(AdviseResult.Continue);

        var innerValidator = new Mock<IRequestPipelineAdvisor<MethodRequest, MethodResponse>>();
        innerValidator.SetupGet(a => a.Order).Returns(0);
        innerValidator.Setup(a => a.AdviseAsync(
                                 It.IsAny<AdviceContext>(), It.IsAny<MethodRequest>(),
                                 It.IsAny<RequestHandlerContinuation<MethodResponse>>(), It.IsAny<CancellationToken>()))
                      .Callback((AdviceContext ctx, MethodRequest req, RequestHandlerContinuation<MethodResponse> _, CancellationToken _) => {
                          innerContext = ctx;
                          events.Add($"validate:{req.RequestId}");
                      })
                      .Returns((AdviceContext _, MethodRequest req, RequestHandlerContinuation<MethodResponse> next, CancellationToken ct) => {
                          if (req.RequestId == "req-reject") {
                              throw new ValidationException([new() { Field = "name", Description = "rejected" }]);
                          }

                          return next(ct);
                      });

        var handler = new RecordingHandler(events);
        var services = new ServiceCollection();
        services.AddSingleton(LoadedRepository().Object);
        services.AddInProcessRequestDispatcher();
        services.AddKeyedSingleton<IRequestHandler<MethodRequest, MethodResponse>>((typeof(MethodEntity), "archive"), handler);
        services.AddSingleton(Registry());
        services.AddSingleton<IResourceMethodRequestAdvisor<MethodEntity, MethodRequest, MethodResponse>>(outerProbe.Object);
        services.AddKeyedSingleton<IRequestPipelineAdvisor<MethodRequest, MethodResponse>>(RequestPipelineStages.Validation, innerValidator.Object);
        services.AddSingleton(cache.Object);
        services.AddSingleton<
            IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>,
            ResourceMethodIdempotencyPipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        services.AddScoped(sp => new ResourceMethodOperationHandler<MethodEntity, MethodRequest, MethodResponse>(
            sp.GetRequiredService<IRepository<MethodEntity>>(),
            sp,
            sp.GetRequiredService<IRequestDispatcher>()));
        services.AddScoped<
            IRequestHandler<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>,
            ResourceMethodDispatchHandler<MethodEntity, MethodRequest, MethodResponse>>();
        await using var provider = services.BuildServiceProvider();

        await Assert.ThrowsAsync<ValidationException>(() =>
            DispatchAsync(provider, "archive", "tenants/t1/hosts/e1", new() { RequestId = "req-reject" }, null));
        Assert.Equal(["validate:req-reject"], events);
        cache.Verify(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Once);

        events.Clear();
        var response = await DispatchAsync(provider, "archive", "tenants/t1/hosts/e1", outerRequest, null);
        Assert.Equal("tenants/t1/hosts/recorded", response.CanonicalName);
        Assert.Equal(["validate:req-keyed", "handler"], events);
        Assert.NotNull(outerContext);
        Assert.NotNull(innerContext);
        Assert.NotSame(outerContext, innerContext);
    }

    private sealed class RecordingHandler(List<string> events) : IRequestHandler<MethodRequest, MethodResponse>
    {
        public Task<MethodResponse> HandleAsync(MethodRequest request, AdviceContext context, CancellationToken ct = default) {
            events.Add("handler");
            return Task.FromResult(new MethodResponse { CanonicalName = "tenants/t1/hosts/recorded" });
        }
    }

    [Fact]
    public async Task Composite_Scope_Retains_Reservation_On_Handler_Failure() {
        var store    = new Dictionary<string, byte[]>();
        var reserved = new List<byte[]>();
        var replaced = new List<byte[]>();
        var cache    = StatefulCache(store, reserved, replaced);
        cache.Setup(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(true);

        var registry     = Registry();
        var registration = registry.GetResource(typeof(MethodEntity))
                        ?? throw new InvalidOperationException("Missing MethodEntity registration.");

        var hostServices = new ServiceCollection();
        hostServices.AddLogging();
        hostServices.Configure<SchemataResourceOptions>(options => options.IdempotencyPendingWait = TimeSpan.Zero);
        hostServices.AddSchemataResources();
        hostServices.AddSingleton(registry);
        hostServices.AddSingleton(cache.Object);
        var hostAdvisor = new Mock<IRequestPipelineAdvisor<MethodRequest, MethodResponse>>();
        hostAdvisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<MethodRequest>(),
                      It.IsAny<RequestHandlerContinuation<MethodResponse>>(), It.IsAny<CancellationToken>()))
                   .Returns((AdviceContext _, MethodRequest _, RequestHandlerContinuation<MethodResponse> next, CancellationToken ct) => next(ct));
        hostServices.AddSingleton<
            IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>,
            ResourceMethodIdempotencyPipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>>();
        await using var hostRoot = hostServices.BuildServiceProvider();

        var tenantServices = new ServiceCollection();
        tenantServices.AddLogging();
        tenantServices.AddResourceExecution(registration);
        tenantServices.AddSingleton(registry);
        tenantServices.AddSingleton(LoadedRepository().Object);
        tenantServices.Replace(ServiceDescriptor.KeyedSingleton<IRequestHandler<MethodRequest, MethodResponse>>(
            (typeof(MethodEntity), "archive"), new ThrowingMethodHandler()));
        await using var tenantRoot = tenantServices.BuildServiceProvider();

        await using var hostScope   = hostRoot.CreateAsyncScope();
        await using var tenantScope = tenantRoot.CreateAsyncScope();
        var composite   = new CompositeServiceProvider(tenantScope.ServiceProvider, hostScope.ServiceProvider, hostAdvisor.Object);

        var envelope = new ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>(
            "archive", "tenants/t1/hosts/e1", new() { RequestId = "req-composite-fail" }, null);

        var dispatcher = composite.GetRequiredService<IRequestDispatcher>();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dispatcher.SendAsync<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>(
                envelope, CancellationToken.None));
        Assert.Equal("boom after handler reached", failure.Message);

        Assert.Single(reserved);

        cache.Verify(c => c.TryRemoveAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()), Times.Never);

        await Assert.ThrowsAsync<AbortedException>(() =>
            dispatcher.SendAsync<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>(
                new("archive", "tenants/t1/hosts/e1", new() { RequestId = "req-composite-fail" }, null),
                CancellationToken.None));
    }

    private sealed class ThrowingMethodHandler : IRequestHandler<MethodRequest, MethodResponse>
    {
        public Task<MethodResponse> HandleAsync(MethodRequest request, AdviceContext context, CancellationToken ct = default) {
            throw new InvalidOperationException("boom after handler reached");
        }
    }

    private sealed class CompositeServiceProvider(
        IServiceProvider                                      tenant,
        IServiceProvider                                      host,
        IRequestPipelineAdvisor<MethodRequest, MethodResponse> hostAdvisor
    ) : IKeyedServiceProvider
    {
        public object? GetKeyedService(Type serviceType, object? serviceKey) {
            if (tenant is IKeyedServiceProvider tenantKeyed
             && tenantKeyed.GetKeyedService(serviceType, serviceKey) is { } tenantService) {
                return tenantService;
            }

            if (host is IKeyedServiceProvider hostKeyed) {
                return hostKeyed.GetKeyedService(serviceType, serviceKey);
            }

            return null;
        }

        public object GetRequiredKeyedService(Type serviceType, object? serviceKey) {
            return GetKeyedService(serviceType, serviceKey)
                ?? throw new InvalidOperationException($"No keyed service for type '{serviceType}' and key '{serviceKey}'.");
        }

        public object? GetService(Type serviceType) {
            if (serviceType == typeof(IRequestDispatcher) || serviceType == typeof(InProcessRequestDispatcher)) {
                return new InProcessRequestDispatcher(this);
            }

            if (serviceType == typeof(IEnumerable<IRequestPipelineAdvisor<MethodRequest, MethodResponse>>)) {
                return new[] { hostAdvisor };
            }

            if (serviceType == typeof(IEnumerable<IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>>)) {
                return host.GetService(serviceType);
            }

            if (serviceType == typeof(ResourceMethodOperationHandler<MethodEntity, MethodRequest, MethodResponse>)) {
                return new ResourceMethodOperationHandler<MethodEntity, MethodRequest, MethodResponse>(
                    tenant.GetRequiredService<IRepository<MethodEntity>>(),
                    this,
                    new InProcessRequestDispatcher(this));
            }

            if (serviceType == typeof(IEnumerable<IRequestHandler<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>>)) {
                return new IRequestHandler<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>[] {
                    new ResourceMethodDispatchHandler<MethodEntity, MethodRequest, MethodResponse>(
                        this.GetRequiredService<ResourceMethodOperationHandler<MethodEntity, MethodRequest, MethodResponse>>()),
                };
            }

            return tenant.GetService(serviceType) ?? host.GetService(serviceType);
        }
    }

    [Fact]
    public async Task Delete_Dispatch_Derives_Parent_And_Sets_Weak_ETag() {
        var detail     = new SoftDetail { CanonicalName = "tenants/t1/hosts/h1", Timestamp = Timestamp };
        var unit       = UnitOfWorkMock.Create();
        var repository = UnitOfWorkMock.Repository<SoftEntity>(unit);
        repository.Setup(r => r.SingleOrDefaultAsync(
                       It.IsAny<Func<IQueryable<SoftEntity>, IQueryable<SoftEntity>>>(),
                       It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<SoftEntity?>(new SoftEntity { Name = "e1", CanonicalName = "tenants/t1/hosts/e1" }));
        var mapper = new Mock<Mapping.Skeleton.ISimpleMapper>();
        mapper.Setup(m => m.Map<SoftEntity, SoftDetail>(It.IsAny<SoftEntity>())).Returns(detail);
        var services = new ServiceCollection();
        services.AddSingleton(repository.Object);
        services.AddSingleton(mapper.Object);
        var mutation = ResourceMutationMock.Create<SoftEntity>();
        mutation.Setup(m => m.DeleteAsync(
                    It.IsAny<SoftEntity>(), It.IsAny<IUnitOfWork?>(), Operations.Delete, It.IsAny<CancellationToken>()))
                .Callback((SoftEntity entity, IUnitOfWork? unit, Operations operation, CancellationToken ct) =>
                    entity.DeleteTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))
                .ReturnsAsync(MutationResult.Applied);
        services.AddSingleton(mutation.Object);
        services.AddSingleton<ResourceOperationHandler<SoftEntity, SoftRequest, SoftDetail, SoftSummary>>();
        services.AddSingleton<
            IRequestHandler<DeleteResourceRequest<SoftEntity, SoftDetail>, DeleteResultBase<SoftDetail>>,
            DefaultDeleteResourceHandler<SoftEntity, SoftRequest, SoftDetail, SoftSummary>>();
        services.AddSingleton<IEntityTagProvider, DefaultEntityTagProvider>();
        services.AddSingleton<
            IRequestPipelineAdvisor<DeleteResourceRequest<SoftEntity, SoftDetail>, DeleteResultBase<SoftDetail>>,
            ResourceDeleteResponsePipelineAdvisor<SoftEntity, SoftDetail>>();
        using var provider = services.BuildServiceProvider();

        var result = await new InProcessRequestDispatcher(provider).SendAsync
            <DeleteResourceRequest<SoftEntity, SoftDetail>, DeleteResultBase<SoftDetail>>(
                new("tenants/t1/hosts/e1", null, null), CancellationToken.None);

        Assert.NotNull(result.Detail);
        Assert.Equal("tenants/t1", result.Detail.Parent);
        Assert.Equal(WeakTag(Timestamp), result.Detail.EntityTag);
    }

    [Fact]
    public void AddResource_Registers_The_Envelope_Handler_And_The_Method_Wraps() {
        var services = new ServiceCollection();
        var registry = new ResourceRegistry();

        services.AddSchemataResources();
        services.AddSingleton(Mock.Of<ICacheProvider>());
        services.AddResource(new ResourceAttribute<MethodEntity, MethodRequest, MethodResponse, MethodResponse> {
            Methods = [new("archive", typeof(MethodHandler))],
        }, registry);

        Assert.Contains(services, service =>
            service.ServiceType
         == typeof(IRequestHandler<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>)
            && service.ImplementationType == typeof(ResourceMethodDispatchHandler<MethodEntity, MethodRequest, MethodResponse>));
        Assert.Contains(services, service =>
            service.ServiceType
         == typeof(IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>)
            && service.ImplementationType == typeof(ResourceMethodResponsePipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>)
            && service.Lifetime == ServiceLifetime.Scoped);
        Assert.Contains(services, service =>
            service.ServiceType
         == typeof(IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>)
            && service.ImplementationType == typeof(ResourceMethodIdempotencyPipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>)
            && service.Lifetime == ServiceLifetime.Scoped);
    }

    [Fact]
    public void Method_Wraps_Order_The_Shaping_Above_The_Idempotency_Commit() {
        Assert.Equal(SecurityOrders.Idempotency,
            new ResourceMethodIdempotencyPipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>().Order);
        Assert.Equal(ResourceDetailResponsePipelineAdvisor.DefaultOrder,
            new ResourceMethodResponsePipelineAdvisor<MethodEntity, MethodRequest, MethodResponse>().Order);
        Assert.True(ResourceDetailResponsePipelineAdvisor.DefaultOrder > SecurityOrders.Idempotency);
    }

    private static Task<MethodResponse> DispatchAsync(
        IServiceProvider   services,
        string             verb,
        string?            name,
        MethodRequest      request,
        ClaimsPrincipal?   principal,
        string?            parent = null
    ) {
        var dispatcher = new InProcessRequestDispatcher(services);
        return dispatcher.SendAsync<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>(
            new(verb, name, request, principal, parent), CancellationToken.None);
    }

    private static ServiceProvider BuildRegisteredCollectionMethod(
        IRequestHandler<MethodRequest, MethodResponse> handler,
        ICacheProvider cache,
        IRequestPipelineAdvisor<MethodRequest, MethodResponse> advisor
    ) {
        var registry = new ResourceRegistry();
        var services = new ServiceCollection();
        services.AddSingleton(registry);
        services.AddSingleton(cache);
        services.AddSingleton(advisor);
        services.AddSingleton(Mock.Of<IRepository<MethodEntity>>());
        services.Configure<SchemataResourceOptions>(options => options.IdempotencyPendingWait = TimeSpan.Zero);
        services.AddResource(new ResourceAttribute<MethodEntity, MethodRequest, MethodResponse, MethodResponse> {
            Methods = [new("batchArchive", typeof(MethodHandler), ResourceMethodScope.Collection)],
        }, registry);
        services.AddKeyedSingleton<IRequestHandler<MethodRequest, MethodResponse>>((typeof(MethodEntity), "batchArchive"), handler);
        return services.BuildServiceProvider();
    }

    private static ServiceProvider BuildServices(
        IRepository<MethodEntity>?                   repository = null,
        IRequestHandler<MethodRequest, MethodResponse>? handler   = null,
        Action<ServiceCollection>?                   configure  = null
    ) {
        var services = new ServiceCollection();
        services.AddSingleton(repository ?? Mock.Of<IRepository<MethodEntity>>());
        services.AddInProcessRequestDispatcher();
        var installed = handler ?? new MethodHandler();
        services.AddKeyedSingleton<IRequestHandler<MethodRequest, MethodResponse>>((typeof(MethodEntity), "archive"), installed);
        services.AddKeyedSingleton<IRequestHandler<MethodRequest, MethodResponse>>((typeof(MethodEntity), "batchArchive"), installed);
        services.AddSingleton(Registry());
        services.AddSingleton(sp => new ResourceMethodOperationHandler<MethodEntity, MethodRequest, MethodResponse>(
            sp.GetRequiredService<IRepository<MethodEntity>>(), sp, new InProcessRequestDispatcher(sp)));
        services.AddSingleton<
            IRequestHandler<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>,
            ResourceMethodDispatchHandler<MethodEntity, MethodRequest, MethodResponse>>();
        configure?.Invoke(services);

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

    private static Mock<IRepository<MethodEntity>> LoadedRepository() {
        var repository = new Mock<IRepository<MethodEntity>>();
        repository.Setup(r => r.SingleOrDefaultAsync(
                       It.IsAny<Func<IQueryable<MethodEntity>, IQueryable<MethodEntity>>>(),
                       It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<MethodEntity?>(new MethodEntity { Name = "e1", CanonicalName = "tenants/t1/hosts/e1" }));
        return repository;
    }

    private static Mock<ICacheProvider> StatefulCache(
        Dictionary<string, byte[]>                              store,
        List<byte[]>                                            reserved,
        List<byte[]>                                            replaced
    ) {
        var cache = new Mock<ICacheProvider>();
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((string key, CancellationToken _) => store.TryGetValue(key, out var value) ? value : null);
        cache.Setup(c => c.TryAddAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .ReturnsAsync((string key, byte[] value, CacheEntryOptions options, CancellationToken _) => {
                  if (!store.TryAdd(key, value)) {
                      return false;
                  }

                  reserved.Add(value);
                  return true;
              });
        cache.Setup(c => c.TryReplaceAsync(
                  It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(),
                  It.IsAny<CancellationToken>()))
             .Callback((string key, byte[] expected, byte[] replacement, CacheEntryOptions options,
                        CancellationToken _) => replaced.Add(replacement))
             .ReturnsAsync((string key, byte[] expected, byte[] replacement, CacheEntryOptions _,
                            CancellationToken _) => {
                  if (!store.TryGetValue(key, out var current) || !current.SequenceEqual(expected)) {
                      return false;
                  }

                  store[key] = replacement;
                  return true;
              });
        return cache;
    }

    private sealed class RecordingEnvelopeAdvisor : IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>
    {
        public List<(string Verb, string? Name, Type Entity)> Observed { get; } = [];

        public int Order => 0;

        public Task<MethodResponse> AdviseAsync(
            AdviceContext                                                          ctx,
            ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>    request,
            RequestHandlerContinuation<MethodResponse>                             next,
            CancellationToken                                                      ct = default
        ) {
            Observed.Add((request.Verb, request.Name, request.GetType().GetGenericArguments()[0]));
            return next(ct);
        }
    }

    private sealed class RecordingMethodEntityAdvisor : IResourceMethodAdvisor<MethodEntity, MethodRequest, MethodResponse>
    {
        public MethodEntity? Entity { get; private set; }

        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext                                     ctx,
            ResourceMethodExecution<MethodEntity, MethodRequest, MethodResponse> execution,
            CancellationToken                                 ct = default
        ) {
            Entity = execution.Entity;
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    [CanonicalName("tenants/{tenant}/hosts/{host}")]
    public sealed class MethodEntity : ICanonicalName
    {
        public string? Tenant        { get; set; }
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    public sealed class MethodRequest : ICanonicalName, ICommand<MethodResponse>, IRequestPrincipal, IRequestIdentification
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
        public string? RequestId     { get; set; }
        public ClaimsPrincipal? Principal { get; set; }
    }

    public sealed class MethodResponse : ICanonicalName, IChild, IFreshness, IConcurrency
    {
        public string? Parent { get; set; }
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
        public string? EntityTag { get; set; }
        public Guid Timestamp { get; set; }
    }

    public sealed class MethodHandler : IRequestHandler<MethodRequest, MethodResponse>
    {
        public int Invocations { get; private set; }

        public MethodRequest? Request { get; private set; }

        public MethodResponse Response { get; set; } = new() { CanonicalName = "tenants/t1/hosts/handled" };

        public Task<MethodResponse> HandleAsync(MethodRequest request, AdviceContext context, CancellationToken ct = default) {
            Invocations++;
            Request = request;
            return Task.FromResult(Response);
        }
    }

    private sealed class NestedMethodHandler(
        MethodRequest failingRequest,
        ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse> nested
    ) : IRequestHandler<MethodRequest, MethodResponse>
    {
        private ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>? _nested = nested;

        public int InvocationCount { get; private set; }

        public Exception? NestedFailure { get; private set; }

        public MethodResponse Response { get; } = new() { CanonicalName = "tenants/t1/hosts/outer" };

        public async Task<MethodResponse> HandleAsync(MethodRequest request, AdviceContext context, CancellationToken ct = default) {
            InvocationCount++;
            if (ReferenceEquals(request, failingRequest)) {
                throw new InvalidOperationException("nested business dispatch failed");
            }

            if (_nested is { } failing) {
                _nested = null;
                try {
                    await new InProcessRequestDispatcher(context.ServiceProvider)
                        .SendAsync<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>(failing, ct);
                } catch (InvalidOperationException failure) {
                    NestedFailure = failure;
                }
            }

            return Response;
        }
    }

    private sealed class ExecutionObservingEnvelopeAdvisor : IRequestPipelineAdvisor<ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse>, MethodResponse>
    {
        public Dictionary<object, ResourceDispatchExecution?> Observed { get; } = new(ReferenceEqualityComparer.Instance);

        public int Order => SecurityOrders.Idempotency + 1;

        public Task<MethodResponse> AdviseAsync(
            AdviceContext                                                       ctx,
            ResourceMethodRequest<MethodEntity, MethodRequest, MethodResponse> request,
            RequestHandlerContinuation<MethodResponse>                          next,
            CancellationToken                                                   ct = default
        ) {
            Observed[request] = request.Dispatch;
            return next(ct);
        }


    }

    /// <summary>A business method with no nested dispatch behavior.</summary>
    public sealed class SilentMethodHandler : IRequestHandler<MethodRequest, MethodResponse>
    {
        public MethodResponse Response { get; } = new() { CanonicalName = "tenants/t1/hosts/silent" };

        public Task<MethodResponse> HandleAsync(MethodRequest request, AdviceContext context, CancellationToken ct = default) {
            return Task.FromResult(Response);
        }
    }

    /// <summary>A business method that fails without reporting its transaction completion.</summary>
    public sealed class FailingMethodHandler : IRequestHandler<MethodRequest, MethodResponse>
    {
        public Task<MethodResponse> HandleAsync(MethodRequest request, AdviceContext context, CancellationToken ct = default) {
            throw new InvalidOperationException("business dispatch failed without reporting");
        }
    }

    [CanonicalName("tenants/{tenant}/hosts/{host}")]
    public sealed class SoftEntity : ICanonicalName, ISoftDelete
    {
        public string? Tenant        { get; set; }
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
        public DateTime? DeleteTime { get; set; }
        public DateTime? PurgeTime { get; set; }
    }

    public sealed class SoftRequest : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }

    public sealed class SoftDetail : ICanonicalName, IChild, IFreshness, IConcurrency
    {
        public string? Parent { get; set; }
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
        public string? EntityTag { get; set; }
        public Guid Timestamp { get; set; }
    }

    public sealed class SoftSummary : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }
}
