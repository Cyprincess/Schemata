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
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Tests;

public class FlowSourceReadScopeShould
{
    [Fact]
    public async Task SourceRead_PassesOwnerAndSoftDeleteOverrides() {
        QueryOptions? observed = null;
        var context = Context(Execution(SourceRepository(options => observed = options)));
        await context.SourceAsync<Source>("source");

        Assert.True(observed is { IgnoreOwner: true, IgnoreSoftDelete: true });
    }

    [Fact]
    public async Task Nested_Plain_Query_Inside_SourceRead_Keeps_DefaultOptions() {
        QueryOptions? sourceOptions = null;
        QueryOptions? nestedOptions = null;
        var sources = new Mock<IRepository<Source>>();
        sources.Setup(r => r.SingleOrDefaultAsync(
                   It.IsAny<Func<IQueryable<Source>, IQueryable<Source>>>(),
                   It.IsAny<CancellationToken>(),
                   It.IsAny<QueryOptions>()))
               .Returns((Func<IQueryable<Source>, IQueryable<Source>> _, CancellationToken _, QueryOptions options) =>
                   new ValueTask<Source?>(ReadAsync(options)));

        async Task<Source?> ReadAsync(QueryOptions options) {
            if (options == default) {
                nestedOptions = options;
                return null;
            }

            sourceOptions = options;
            await sources.Object.SingleOrDefaultAsync(q => q, default);
            return new Source { CanonicalName = "sources/one" };
        }

        var execution = Execution(sources);
        var context = Context(execution);

        await context.SourceAsync<Source>("source");

        Assert.True(sourceOptions is { IgnoreOwner: true, IgnoreSoftDelete: true });
        Assert.Equal(default(QueryOptions), nestedOptions);
    }

    [Fact]
    public async Task Parallel_SourceReads_On_Distinct_Repositories_Keep_Their_Own_Options() {
        QueryOptions? first  = null;
        QueryOptions? second = null;
        var left  = SourceRepository(options => first = options);
        var right = SourceRepository(options => second = options);

        await Task.WhenAll(
            Context(Execution(left)).SourceAsync<Source>("source").AsTask(),
            Context(Execution(right)).SourceAsync<Source>("source").AsTask());

        Assert.True(first is { IgnoreOwner: true, IgnoreSoftDelete: true });
        Assert.True(second is { IgnoreOwner: true, IgnoreSoftDelete: true });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlowStartProcessHandler_Executes_Inner_Command_And_Advisors_Without_Public_Dispatch(bool withSource) {
        var outbound = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "u1")], "Test"));
        var advised = new List<string>();
        var started = new SchemataProcess { CanonicalName = "processes/p1", DefinitionName = "approval" };

        var sourceEntity = new Source { Name = "one", CanonicalName = "sources/one" };
        var sourceRepo = new Mock<IRepository<Source>>();
        sourceRepo.Setup(r => r.SingleOrDefaultAsync(
                      It.IsAny<Func<IQueryable<Source>, IQueryable<Source>>>(),
                      It.IsAny<CancellationToken>(),
                      It.IsAny<QueryOptions>()))
                  .Returns(new ValueTask<Source?>(sourceEntity));
        var resolver = new Mock<IResourceTypeResolver>(MockBehavior.Strict);
        resolver.Setup(r => r.Resolve("sources/one")).Returns(typeof(Source));
        var registry = new Mock<IProcessRegistry>(MockBehavior.Strict);
        registry.Setup(r => r.GetRegistration("approval", "1")).Returns(new ProcessRegistration {
            Name = "approval",
            Engine = "StateMachine",
            Definition = new() { Name = "approval" },
            SourceTypes = new Dictionary<string, FlowSourceDescriptor> {
                ["source"] = new() { BindingName = "source", SourceType = typeof(Source), Projection = FlowSourceProjection.Auto },
            },
        });

        var innerAdvisor = new Mock<IRequestPipelineAdvisor<StartProcessRequest, SchemataProcess>>();
        innerAdvisor.SetupGet(a => a.Order).Returns(0);
        innerAdvisor.Setup(a => a.AdviseAsync(
                        It.IsAny<AdviceContext>(), It.IsAny<StartProcessRequest>(),
                        It.IsAny<RequestHandlerContinuation<SchemataProcess>>(), It.IsAny<CancellationToken>()))
                    .Returns((AdviceContext _, StartProcessRequest req, RequestHandlerContinuation<SchemataProcess> next, CancellationToken ct) => {
                        advised.Add(req.SourceCanonicalName ?? "empty");
                        return next(ct);
                    });

        var innerHandler = new Mock<IRequestHandler<StartProcessRequest, SchemataProcess>>(MockBehavior.Strict);
        innerHandler.Setup(h => h.HandleAsync(
                        It.Is<StartProcessRequest>(r => r.DefinitionName == "approval"
                                                     && ReferenceEquals(r.Principal, principal)
                                                     && r.SourceCanonicalName == (withSource ? "sources/one" : null)),
                        It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(started);

        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddSingleton(outbound.Object);
        services.AddSingleton(sourceRepo.Object);
        services.AddSingleton(resolver.Object);
        services.AddSingleton(registry.Object);
        services.AddSingleton(innerAdvisor.Object);
        services.AddSingleton(innerHandler.Object);
        await using var provider = services.BuildServiceProvider();

        var handler = new FlowStartProcessHandler(
            provider.GetRequiredService<IRequestExecutor>(),
            new(resolver.Object, registry.Object, provider));
        var request = new StartProcessInstanceRequest {
            DefinitionName = "approval",
            Source = withSource ? "sources/one" : null,
            Principal = principal,
        };

        var result = await handler.HandleAsync(request, new AdviceContext(provider), CancellationToken.None);

        Assert.Same(started, result);
        Assert.Equal([withSource ? "sources/one" : "empty"], advised);
        innerHandler.VerifyAll();
        outbound.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Outer_Flow_Method_Handlers_Use_Executor_Without_Public_Dispatch() {
        var outbound  = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "u2")], "Test"));
        var snapshot  = new ProcessSnapshot {
            Process = new() { CanonicalName = "processes/p1" },
            Tokens = [],
            Transitions = [],
        };

        var complete  = new Mock<IRequestHandler<Schemata.Flow.Foundation.Commands.CompleteActivityRequest, ProcessSnapshot>>(MockBehavior.Strict);
        complete.Setup(h => h.HandleAsync(It.Is<Schemata.Flow.Foundation.Commands.CompleteActivityRequest>(r => r.ProcessCanonicalName == "processes/p1" && ReferenceEquals(r.Principal, principal)),
                           It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(snapshot);
        var correlate = new Mock<IRequestHandler<Schemata.Flow.Foundation.Commands.CorrelateMessageRequest, ProcessSnapshot>>(MockBehavior.Strict);
        correlate.Setup(h => h.HandleAsync(It.Is<Schemata.Flow.Foundation.Commands.CorrelateMessageRequest>(r => r.ProcessCanonicalName == "processes/p1" && r.MessageName == "msg" && ReferenceEquals(r.Principal, principal)),
                            It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(snapshot);
        var signal    = new Mock<IRequestHandler<Schemata.Flow.Foundation.Commands.ThrowSignalRequest, IReadOnlyList<SignalDeliveryResult>>>(MockBehavior.Strict);
        signal.Setup(h => h.HandleAsync(It.Is<Schemata.Flow.Foundation.Commands.ThrowSignalRequest>(r => r.SignalName == "sig" && ReferenceEquals(r.Principal, principal)),
                         It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync([]);
        var cancel    = new Mock<IRequestHandler<Schemata.Flow.Foundation.Commands.CancelTokenRequest, ProcessSnapshot>>(MockBehavior.Strict);
        cancel.Setup(h => h.HandleAsync(It.Is<Schemata.Flow.Foundation.Commands.CancelTokenRequest>(r => r.ProcessCanonicalName == "processes/p1" && r.TokenCanonicalName == "processes/p1/tokens/t1" && ReferenceEquals(r.Principal, principal)),
                         It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(snapshot);
        var terminate = new Mock<IRequestHandler<Schemata.Flow.Foundation.Commands.TerminateProcessRequest, ProcessSnapshot>>(MockBehavior.Strict);
        terminate.Setup(h => h.HandleAsync(It.Is<Schemata.Flow.Foundation.Commands.TerminateProcessRequest>(r => r.ProcessCanonicalName == "processes/p1" && ReferenceEquals(r.Principal, principal)),
                            It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(snapshot);

        var tokens = new Mock<IRepository<SchemataProcessToken>>();
        tokens.Setup(r => r.SingleOrDefaultAsync(
                  It.IsAny<Func<IQueryable<SchemataProcessToken>, IQueryable<SchemataProcessToken>>>(),
                  It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
              .Returns(new ValueTask<SchemataProcessToken?>(new SchemataProcessToken {
                  CanonicalName = "processes/p1/tokens/t1",
                  Process = "processes/p1",
              }));

        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddSingleton(outbound.Object);
        services.AddSingleton(complete.Object);
        services.AddSingleton(correlate.Object);
        services.AddSingleton(signal.Object);
        services.AddSingleton(cancel.Object);
        services.AddSingleton(terminate.Object);
        await using var provider = services.BuildServiceProvider();
        var executor = provider.GetRequiredService<IRequestExecutor>();
        var advice   = new AdviceContext(provider);

        Assert.Same(snapshot, await new CompleteActivityHandler(executor).HandleAsync(
            new() { CanonicalName = "processes/p1", Principal = principal }, advice, default));
        Assert.Same(snapshot, await new CorrelateMessageHandler(executor).HandleAsync(
            new() { CanonicalName = "processes/p1", MessageName = "msg", Principal = principal }, advice, default));
        Assert.NotNull(await new ThrowSignalHandler(executor).HandleAsync(
            new() { SignalName = "sig", Principal = principal }, advice, default));
        Assert.Same(snapshot, await new CancelTokenHandler<SchemataProcessToken>(executor, tokens.Object).HandleAsync(
            new() { CanonicalName = "processes/p1/tokens/t1", Principal = principal }, advice, default));
        Assert.Same(snapshot, await new TerminateProcessHandler(executor).HandleAsync(
            new() { CanonicalName = "processes/p1", Principal = principal }, advice, default));

        complete.VerifyAll();
        correlate.VerifyAll();
        signal.VerifyAll();
        cancel.VerifyAll();
        terminate.VerifyAll();
        outbound.VerifyNoOtherCalls();
    }

    private static Mock<IRepository<Source>> SourceRepository(Action<QueryOptions> observe) {
        var repository = new Mock<IRepository<Source>>();
        repository.Setup(r => r.Join(It.IsAny<IUnitOfWork>()));
        repository.Setup(r => r.SingleOrDefaultAsync(
                      It.IsAny<Func<IQueryable<Source>, IQueryable<Source>>>(),
                      It.IsAny<CancellationToken>(),
                      It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<Source>, IQueryable<Source>> _, CancellationToken _, QueryOptions options) => {
                      observe(options);
                      return new ValueTask<Source?>(new Source { CanonicalName = "sources/one" });
                  });
        return repository;
    }

    private static FlowExecutionContext Execution(Mock<IRepository<Source>> sources) {
        var services = new ServiceCollection()
                      .AddSingleton(sources.Object)
                      .AddSingleton(new Mock<IRepository<SchemataProcessSource>>().Object)
                      .BuildServiceProvider();
        return new(Mock.Of<IUnitOfWork>(), services) {
            CreateProcessAsync  = (_, _) => Task.CompletedTask,
            CreateTokenAsync    = (_, _) => Task.CompletedTask,
            PersistSnapshotAsync = (_, _) => Task.CompletedTask,
            FindSourceBinding   = (_, _, _) => new SchemataProcessSource {
                Name       = "source",
                Source     = "sources/one",
                SourceType = typeof(Source).FullName!,
            },
        };
    }

    private static FlowTaskContext Context(FlowExecutionContext execution) {
        return new(new(),
                   new SchemataProcess { CanonicalName = "processes/one" },
                   new SchemataProcessToken { CanonicalName = "tokens/one" },
                   execution);
    }

    [CanonicalName("sources/{source}")]
    public sealed class Source : ICanonicalName
    {
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
    }
}
