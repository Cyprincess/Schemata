using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Entity.Repository;
using Schemata.Abstractions.Exceptions;
using Schemata.Flow.Foundation;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;
using Schemata.Tests.Shared;
using Xunit;
using IFlowRuntime = Schemata.Flow.Skeleton.Runtime.IFlowRuntime<
    Schemata.Flow.Skeleton.Entities.SchemataProcess,
    Schemata.Flow.Skeleton.Entities.SchemataProcessToken,
    Schemata.Flow.Skeleton.Entities.SchemataProcessTransition>;
using CompleteActivityRequest = Schemata.Flow.Foundation.Commands.CompleteActivityRequest;
using StartProcessRequest = Schemata.Flow.Foundation.Commands.StartProcessRequest;

namespace Schemata.Flow.Foundation.Integration.Tests;

/// <summary>
///     Proves the AIP-136 verb envelope reaches Flow's original command handlers through the
///     dispatcher and exposes (verb, name, entity) to wrap-position advisors on both entry styles:
///     a direct <see cref="IRequestDispatcher" /> envelope dispatch and the
///     <see cref="FlowRunner" /> facade.
/// </summary>
public sealed class FlowMethodEnvelopeShould
{
    [Fact]
    public async Task Start_Envelope_Dispatch_Runs_The_Start_Handler_And_Exposes_The_Verb_To_Wraps() {
        var wrap    = new RecordingStartEnvelopeAdvisor();
        var command = new RecordingStartCommandAdvisor();
        var harness = CreateHarness(services => {
            services.AddSingleton<IRequestPipelineAdvisor<ResourceMethodRequest<SchemataProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>>(wrap);
            services.AddSingleton<IRequestPipelineAdvisor<StartProcessRequest, SchemataProcess>>(command);
        });
        var dispatcher = harness.Services.GetRequiredService<IRequestDispatcher>();
        var principal  = new ClaimsPrincipal(new ClaimsIdentity());

        var execution = new ResourceDispatchExecution();
        var envelope = new ResourceMethodRequest<SchemataProcess, StartProcessRequest, SchemataProcess>(
            FlowConstants.Operations.Start,
            null,
            new("envelope-process", Source: null, SourceType: null, SourceCanonicalName: null, Options: null, principal),
            principal) { Dispatch = execution };
        var process = await dispatcher.SendAsync<ResourceMethodRequest<SchemataProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>(
            envelope, CancellationToken.None);


        Assert.Equal(ResourceDispatchOutcome.Committed, execution.Outcome);

        var observed = Assert.Single(wrap.Observed);
        Assert.Equal(FlowConstants.Operations.Start, observed.Verb);
        Assert.Null(observed.Name);
        Assert.Equal(typeof(SchemataProcess), observed.Entity);
        Assert.NotNull(process.CanonicalName);
        Assert.Equal(1, command.Count);
        Assert.Equal(1, harness.EngineStarts);
    }

    [Fact]
    public async Task Start_Facade_Wraps_The_Verb_Envelope() {
        var wrap    = new RecordingStartEnvelopeAdvisor();
        var command = new RecordingStartCommandAdvisor();
        var harness = CreateHarness(services => {
            services.AddSingleton<IRequestPipelineAdvisor<ResourceMethodRequest<SchemataProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>>(wrap);
            services.AddSingleton<IRequestPipelineAdvisor<StartProcessRequest, SchemataProcess>>(command);
        });
        var facade = harness.Services.GetRequiredService<FlowRunner>();

        await facade.StartAsync("envelope-process", null, null, CancellationToken.None);

        var observed = Assert.Single(wrap.Observed);
        Assert.Equal(FlowConstants.Operations.Start, observed.Verb);
        Assert.Null(observed.Name);
        Assert.Equal(typeof(SchemataProcess), observed.Entity);
        Assert.Equal(1, command.Count);
        Assert.Equal(1, harness.EngineStarts);
    }

    [Fact]
    public async Task Complete_Envelope_Dispatch_Exposes_The_Verb_And_The_Process_Name_To_Wraps() {
        var wrap    = new RecordingCompleteEnvelopeAdvisor();
        var command = new RecordingCompleteCommandAdvisor();
        var harness = CreateHarness(services => {
            services.AddSingleton<IRequestPipelineAdvisor<ResourceMethodRequest<SchemataProcess, CompleteActivityRequest, ProcessSnapshot>, ProcessSnapshot>>(wrap);
            services.AddSingleton<IRequestPipelineAdvisor<CompleteActivityRequest, ProcessSnapshot>>(command);
        });
        var dispatcher = harness.Services.GetRequiredService<IRequestDispatcher>();

        var snapshot = await dispatcher.SendAsync<ResourceMethodRequest<SchemataProcess, CompleteActivityRequest, ProcessSnapshot>, ProcessSnapshot>(
            new(FlowConstants.Operations.Complete, "processes/p1", new("processes/p1", null, null), null),
            CancellationToken.None);

        var observed = Assert.Single(wrap.Observed);
        Assert.Equal(FlowConstants.Operations.Complete, observed.Verb);
        Assert.Equal("processes/p1", observed.Name);
        Assert.Equal(typeof(SchemataProcess), observed.Entity);
        Assert.Equal("processes/p1", snapshot.Process.CanonicalName);
        Assert.Equal(1, command.Count);
    }

    [Fact]
    public async Task Complete_Facade_Wraps_The_Verb_Envelope_With_The_Process_Name() {
        var wrap    = new RecordingCompleteEnvelopeAdvisor();
        var command = new RecordingCompleteCommandAdvisor();
        var harness = CreateHarness(services => {
            services.AddSingleton<IRequestPipelineAdvisor<ResourceMethodRequest<SchemataProcess, CompleteActivityRequest, ProcessSnapshot>, ProcessSnapshot>>(wrap);
            services.AddSingleton<IRequestPipelineAdvisor<CompleteActivityRequest, ProcessSnapshot>>(command);
        });
        var facade = harness.Services.GetRequiredService<FlowRunner>();

        await facade.CompleteAsync(
            new() { Name = "p1", CanonicalName = "processes/p1", DefinitionName = "envelope-process", DefinitionVersion = "1" },
            null, null, CancellationToken.None);

        var observed = Assert.Single(wrap.Observed);
        Assert.Equal(FlowConstants.Operations.Complete, observed.Verb);
        Assert.Equal("processes/p1", observed.Name);
        Assert.Equal(typeof(SchemataProcess), observed.Entity);
        Assert.Equal(1, command.Count);
    }

    [Fact]
    public async Task Authorization_Only_Denies_And_Matching_Permission_Allows_Start() {
        var denied = CreateHarness(services => {
            services.Configure<SchemataSecurityOptions>(_ => { });
            services.AddScoped<IPermissionResolver, DefaultPermissionResolver>();
            services.AddScoped<IPermissionMatcher, DefaultPermissionMatcher>();
            new SchemataFlowBuilder(new(), services).WithAuthorization();
        });
        var deniedDispatcher = denied.Services.GetRequiredService<IRequestDispatcher>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));

        await Assert.ThrowsAsync<PermissionDeniedException>(() => deniedDispatcher.SendAsync<ResourceMethodRequest<SchemataProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>(
            new(FlowConstants.Operations.Start, null, new("envelope-process", null, null, null, null, principal), principal), CancellationToken.None));
        await Assert.ThrowsAsync<PermissionDeniedException>(() => deniedDispatcher.SendAsync<ResourceMethodRequest<SchemataProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>(
            new(FlowConstants.Operations.Start, null, new("envelope-process", null, null, null, null, null), null), CancellationToken.None));
        Assert.Equal(0, denied.EngineStarts);

        var allowed = CreateHarness(services => {
            services.Configure<SchemataSecurityOptions>(_ => { });
            services.AddScoped<IPermissionResolver, DefaultPermissionResolver>();
            services.AddScoped<IPermissionMatcher, DefaultPermissionMatcher>();
            new SchemataFlowBuilder(new(), services).WithAuthorization();
        });
        var allowedDispatcher = allowed.Services.GetRequiredService<IRequestDispatcher>();
        var allowedPrincipal = new ClaimsPrincipal(new ClaimsIdentity([new("role", "schemata-process.start")], "test"));

        var result = await allowedDispatcher.SendAsync<ResourceMethodRequest<SchemataProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>(
            new(FlowConstants.Operations.Start, null, new("envelope-process", null, null, null, null, allowedPrincipal), allowedPrincipal), CancellationToken.None);
        Assert.StartsWith("processes/", result.CanonicalName);
        Assert.Equal("envelope-process", result.DefinitionName);
        Assert.Equal(1, allowed.EngineStarts);
    }

    [Fact]
    public async Task Combined_Security_Requires_Authentication_And_Start_Permission() {
        var harness = CreateHarness(services => {
            services.Configure<SchemataSecurityOptions>(_ => { });
            services.AddScoped<IPermissionResolver, DefaultPermissionResolver>();
            services.AddScoped<IPermissionMatcher, DefaultPermissionMatcher>();
            new SchemataFlowBuilder(new(), services).WithAuthentication().WithAuthorization();
        });
        var dispatcher = harness.Services.GetRequiredService<IRequestDispatcher>();

        Task<SchemataProcess> StartAsync(ClaimsPrincipal? principal) =>
            dispatcher.SendAsync<ResourceMethodRequest<SchemataProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>(
                new(FlowConstants.Operations.Start, null, new("envelope-process", null, null, null, null, principal), principal), CancellationToken.None);

        await Assert.ThrowsAsync<UnauthenticatedException>(() => StartAsync(null));
        Assert.Equal(0, harness.EngineStarts);

        var denied = new ClaimsPrincipal(new ClaimsIdentity([new("role", "unrelated.read")], "test"));
        await Assert.ThrowsAsync<PermissionDeniedException>(() => StartAsync(denied));
        Assert.Equal(0, harness.EngineStarts);

        var allowed = new ClaimsPrincipal(new ClaimsIdentity([new("role", "schemata-process.start")], "test"));
        var process = await StartAsync(allowed);

        Assert.StartsWith("processes/", process.CanonicalName);
        Assert.Equal("envelope-process", process.DefinitionName);
        Assert.Equal(1, harness.EngineStarts);
    }

    private static Harness CreateHarness(Action<IServiceCollection>? advisors = null) {
        var registration = new ProcessRegistration {
            Name          = "envelope-process",
            Engine        = FlowConstants.Engines.StateMachine,
            Definition    = new EnvelopeProcess(),
        };

        var harness = new Harness();
        var engine  = new Mock<IFlowRuntime>();
        engine.Setup(e => e.StartAsync(
                  It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(), It.IsAny<FlowExecutionContext>(),
                  It.IsAny<CancellationToken>()))
              .Returns((ProcessDefinition _, SchemataProcess process, FlowExecutionContext _, CancellationToken _) => {
                  harness.EngineStarts++;
                  return new(new ProcessSnapshot { Process = process, Tokens = [], Transitions = [] });
              });
        engine.Setup(e => e.AdvanceAsync(
                  It.IsAny<ProcessDefinition>(), It.IsAny<SchemataProcess>(), It.IsAny<IReadOnlyList<SchemataProcessToken>>(),
                  It.IsAny<FlowExecutionContext>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
              .Returns((ProcessDefinition _, SchemataProcess process, IReadOnlyList<SchemataProcessToken> tokens,
                        FlowExecutionContext _, string? _, CancellationToken _) =>
                            new(new ProcessSnapshot { Process = process, Tokens = tokens, Transitions = [] }));

        var registry = new Mock<IProcessRegistry>();
        registry.Setup(r => r.GetRegistration("envelope-process", "1")).Returns(registration);

        var collection = new ServiceCollection()
                        .AddLogging()
                        .AddScoped(typeof(IResourceMutation<>), typeof(ResourceMutation<>))
                        .AddSingleton(registry.Object)
                        .AddSingleton<IOptions<SchemataFlowOptions>>(Options.Create(new SchemataFlowOptions()))
                        .AddSingleton(Repository(new SchemataProcess {
                            Name              = "p1",
                            CanonicalName     = "processes/p1",
                            DefinitionName    = "envelope-process",
                            DefinitionVersion = "1",
                        }).Object)
                        .AddSingleton(Repository<SchemataProcessToken>().Object)
                        .AddSingleton(Repository<SchemataProcessTransition>().Object)
                        .AddSingleton(Repository<SchemataProcessSource>().Object)
                        .AddSingleton(Repository<SchemataProcessCompensation>().Object)
                        .AddKeyedSingleton<IFlowRuntime>(FlowConstants.Engines.StateMachine, engine.Object);
        advisors?.Invoke(collection);
        collection.AddSchemataFlow();

        harness.Services = collection.BuildServiceProvider();
        return harness;
    }

    private static Mock<IRepository<T>> Repository<T>(params T[] items)
        where T : class {
        var data       = items.ToList();
        var repository = new Mock<IRepository<T>>();
        repository.Setup(r => r.AdviceContext).Returns(new AdviceContext(new ServiceCollection().BuildServiceProvider()));
        repository.Setup(r => r.Join(It.IsAny<IUnitOfWork>()));
        repository.Setup(r => r.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(Mock.Of<IUnitOfWork>());
        repository.Setup(r => r.AddAsync(It.IsAny<T>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                  .ReturnsAsync((T entity, CancellationToken _, MutationOptions _) => {
                      FlowTestCreation.Assign(entity);
                      data.Add(entity);
                      return MutationResult.Applied;
                  });
        repository.Setup(r => r.UpdateAsync(It.IsAny<T>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>())).ReturnsAsync(MutationResult.Applied);
        repository.Setup(r => r.ListAsync<T>(It.IsAny<Func<IQueryable<T>, IQueryable<T>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<T>, IQueryable<T>> predicate, CancellationToken _, QueryOptions _) => Async(predicate(data.AsQueryable()).ToList()));
        repository.Setup(r => r.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<T>, IQueryable<T>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<T>, IQueryable<T>> predicate, CancellationToken _, QueryOptions _) => new(predicate(data.AsQueryable()).SingleOrDefault()));
        repository.Setup(r => r.FirstOrDefaultAsync(It.IsAny<Func<IQueryable<T>, IQueryable<T>>>(), It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<T>, IQueryable<T>> predicate, CancellationToken _, QueryOptions _) => new(predicate(data.AsQueryable()).FirstOrDefault()));
        return repository;
    }

    private static async IAsyncEnumerable<T> Async<T>(IEnumerable<T> items) {
        foreach (var item in items) {
            yield return item;
        }

        await Task.CompletedTask;
    }

    private sealed class RecordingStartEnvelopeAdvisor : IRequestPipelineAdvisor<ResourceMethodRequest<SchemataProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>
    {
        public List<(string Verb, string? Name, Type Entity)> Observed { get; } = [];

        public int Order => 0;

        public Task<SchemataProcess> AdviseAsync(
            AdviceContext                                                              ctx,
            ResourceMethodRequest<SchemataProcess, StartProcessRequest, SchemataProcess> request,
            RequestHandlerContinuation<SchemataProcess>                                 next,
            CancellationToken                                                          ct = default
        ) {
            Observed.Add((request.Verb, request.Name, request.GetType().GetGenericArguments()[0]));
            return next(ct);
        }
    }

    private sealed class RecordingCompleteEnvelopeAdvisor : IRequestPipelineAdvisor<ResourceMethodRequest<SchemataProcess, CompleteActivityRequest, ProcessSnapshot>, ProcessSnapshot>
    {
        public List<(string Verb, string? Name, Type Entity)> Observed { get; } = [];

        public int Order => 0;

        public Task<ProcessSnapshot> AdviseAsync(
            AdviceContext                                                                      ctx,
            ResourceMethodRequest<SchemataProcess, CompleteActivityRequest, ProcessSnapshot>    request,
            RequestHandlerContinuation<ProcessSnapshot>                                         next,
            CancellationToken                                                                  ct = default
        ) {
            Observed.Add((request.Verb, request.Name, request.GetType().GetGenericArguments()[0]));
            return next(ct);
        }
    }

    private sealed class RecordingStartCommandAdvisor : IRequestPipelineAdvisor<StartProcessRequest, SchemataProcess>
    {
        public int Count { get; private set; }

        public int Order => 0;

        public Task<SchemataProcess> AdviseAsync(
            AdviceContext                                ctx,
            StartProcessRequest                          request,
            RequestHandlerContinuation<SchemataProcess> next,
            CancellationToken                            ct = default) {
            Count++;
            return next(ct);
        }
    }

    private sealed class RecordingCompleteCommandAdvisor : IRequestPipelineAdvisor<CompleteActivityRequest, ProcessSnapshot>
    {
        public int Count { get; private set; }

        public int Order => 0;

        public Task<ProcessSnapshot> AdviseAsync(
            AdviceContext                               ctx,
            CompleteActivityRequest                     request,
            RequestHandlerContinuation<ProcessSnapshot> next,
            CancellationToken                           ct = default) {
            Count++;
            return next(ct);
        }
    }

    private sealed class Harness
    {
        public ServiceProvider Services { get; set; } = null!;

        public int EngineStarts { get; set; }
    }

    private sealed class EnvelopeProcess : ProcessDefinition;
}
