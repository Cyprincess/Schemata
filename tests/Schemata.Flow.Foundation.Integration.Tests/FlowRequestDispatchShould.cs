using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Core.Features;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.StateMachine.Features;
using Schemata.Dispatch;
using Schemata.Tests.Shared;
using Xunit;
using SchemataFlowFeature = Schemata.Flow.Foundation.Features.SchemataFlowFeature<
    Schemata.Flow.Skeleton.Entities.SchemataProcess,
    Schemata.Flow.Skeleton.Entities.SchemataProcessToken,
    Schemata.Flow.Skeleton.Entities.SchemataProcessTransition,
    Schemata.Flow.Skeleton.Entities.SchemataProcessCompensation,
    Schemata.Flow.Skeleton.Entities.SchemataProcessParticipant,
    Schemata.Flow.Skeleton.Entities.SchemataProcessSource,
    Schemata.Flow.Skeleton.Entities.SchemataFlowEffectIntent>;
using SchemataFlowStateMachineFeature = Schemata.Flow.StateMachine.Features.SchemataFlowStateMachineFeature<
    Schemata.Flow.Skeleton.Entities.SchemataProcess,
    Schemata.Flow.Skeleton.Entities.SchemataProcessToken,
    Schemata.Flow.Skeleton.Entities.SchemataProcessTransition>;

namespace Schemata.Flow.Foundation.Integration.Tests;

public sealed class FlowRequestDispatchShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartAsync_Uses_The_Application_Handler_Once(bool useUnkeyedOverride) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<SchemataFlowOptions>();

        var keyed = new Mock<IRequestHandler<StartProcessRequest, SchemataProcess>>(MockBehavior.Strict);
        var unkeyed = new Mock<IRequestHandler<StartProcessRequest, SchemataProcess>>(MockBehavior.Strict);
        var selected = useUnkeyedOverride ? unkeyed : keyed;
        selected.Setup(handler => handler.HandleAsync(
                     It.IsAny<StartProcessRequest>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((StartProcessRequest request, AdviceContext _, CancellationToken _) =>
                    new SchemataProcess { DefinitionName = request.DefinitionName, CanonicalName = "processes/custom" });

        services.AddKeyedScoped<IRequestHandler<StartProcessRequest, SchemataProcess>>(FlowConstants.Handlers.Default, (_, _) => keyed.Object);
        if (useUnkeyedOverride) {
            services.AddScoped<IRequestHandler<StartProcessRequest, SchemataProcess>>(_ => unkeyed.Object);
        }
        Configure(new SchemataFlowFeature(), services);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var process = await scope.ServiceProvider.GetRequiredService<IFlowRunner>().StartAsync("consumer-process");

        Assert.Equal("consumer-process", process.DefinitionName);
        Assert.Equal("processes/custom", process.CanonicalName);
        selected.Verify(handler => handler.HandleAsync(
            It.IsAny<StartProcessRequest>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StartAsync_With_Foundation_And_StateMachine_Starts_Without_Event_Publisher() {
        var processes     = Repository<SchemataProcess>();
        var tokens        = Repository<SchemataProcessToken>();
        var transitions   = Repository<SchemataProcessTransition>();
        var sources       = Repository<SchemataProcessSource>();
        var compensations = Repository<SchemataProcessCompensation>();
        processes.Setup(repository => repository.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(Mock.Of<IUnitOfWork>());

        var services = new ServiceCollection()
                      .AddLogging()
                      .AddScoped(typeof(IResourceMutation<>), typeof(ResourceMutation<>))
                      .AddSingleton(processes.Object)
                      .AddSingleton(tokens.Object)
                      .AddSingleton(transitions.Object)
                      .AddSingleton(sources.Object)
                      .AddSingleton(compensations.Object);
        services.Configure<SchemataFlowOptions>(options => options.Configurations.Add(new() {
            Name           = "standalone",
            DefinitionType = typeof(StandaloneProcess),
        }));
        Configure(new SchemataFlowStateMachineFeature(), services);
        Configure(new SchemataFlowFeature(), services);

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();
        var runner  = scope.ServiceProvider.GetRequiredService<IFlowRunner>();
        var process = await runner.StartAsync("standalone");

        Assert.Equal("standalone", process.DefinitionName);
        processes.Verify(repository => repository.AddAsync(
            It.Is<SchemataProcess>(stored => stored.DefinitionName == "standalone"),
            It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Validate_Registrations_Only_With_The_Selected_Engine(bool stateMachine) {
        var services = new ServiceCollection().AddOptions();
        if (stateMachine) {
            Configure(new SchemataFlowStateMachineFeature(), services);
        }
        Configure(new SchemataFlowFeature(), services);
        await using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<IProcessRegistry>();
        if (!stateMachine) {
            var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                registry.RegisterAsync<StandaloneProcess>().AsTask());
            Assert.Contains("Flow runtime 'statemachine' is not registered.", missing.Message, StringComparison.Ordinal);
            Assert.Null(registry.GetRegistration(nameof(StandaloneProcess)));
            return;
        }

        var invalid = await Assert.ThrowsAsync<FailedPreconditionException>(() =>
            registry.RegisterAsync<AmbiguousStartProcess>().AsTask());
        Assert.Equal(FlowResources.STATE_MACHINE_START_EVENT_OUTGOING,
            Assert.Single(invalid.Details!.OfType<ErrorInfoDetail>()).Reason);
        Assert.Null(registry.GetRegistration(nameof(AmbiguousStartProcess)));
        await registry.RegisterAsync<StandaloneProcess>();
        Assert.Equal(nameof(StandaloneProcess), registry.GetRegistration(nameof(StandaloneProcess))!.Name);
    }

    private sealed class AmbiguousStartProcess : ProcessDefinition
    {
        public AmbiguousStartProcess() {
            var start = new StartEvent { Name = "Start" };
            var review = new UserTask { Name = "Review" };
            var end = new EndEvent { Name = "End" };
            Elements.AddRange([start, review, end]);
            Flows.AddRange([
                new() { Source = start, Target = review },
                new() { Source = start, Target = end },
                new() { Source = review, Target = end },
            ]);
        }
    }

    private static void Configure(FeatureBase feature, IServiceCollection services) {
        feature.ConfigureServices(
            services,
            new(),
            new(),
            new ConfigurationBuilder().Build(),
            Mock.Of<IWebHostEnvironment>()
        );
    }

    private static Mock<IRepository<TEntity>> Repository<TEntity>()
        where TEntity : class {
        var data       = new List<TEntity>();
        var repository = new Mock<IRepository<TEntity>>();
        repository.Setup(current => current.AdviceContext).Returns(new AdviceContext(new ServiceCollection().BuildServiceProvider()));
        repository.Setup(current => current.Join(It.IsAny<IUnitOfWork>()));
        repository.Setup(current => current.Begin(It.IsAny<System.Data.IsolationLevel?>())).Returns(Mock.Of<IUnitOfWork>());
        repository.Setup(current => current.AddAsync(It.IsAny<TEntity>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                  .ReturnsAsync((TEntity entity, CancellationToken _, MutationOptions _) => {
                      FlowTestCreation.Assign(entity);
                      data.Add(entity);
                      return MutationResult.Applied;
                  });
        repository.Setup(current => current.UpdateAsync(It.IsAny<TEntity>(), It.IsAny<CancellationToken>(), It.IsAny<MutationOptions>()))
                  .ReturnsAsync(MutationResult.Applied);
        repository.Setup(current => current.ListAsync<TEntity>(
                             It.IsAny<Func<IQueryable<TEntity>, IQueryable<TEntity>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<TEntity>, IQueryable<TEntity>> query, CancellationToken _, QueryOptions _) =>
                               AsAsyncEnumerable(query(data.AsQueryable()).ToList()));
        repository.Setup(current => current.SingleOrDefaultAsync(
                             It.IsAny<Func<IQueryable<TEntity>, IQueryable<TEntity>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<TEntity>, IQueryable<TEntity>> query, CancellationToken _, QueryOptions _) =>
                               new(query(data.AsQueryable()).SingleOrDefault()));
        repository.Setup(current => current.FirstOrDefaultAsync(
                             It.IsAny<Func<IQueryable<TEntity>, IQueryable<TEntity>>>(),
                             It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<TEntity>, IQueryable<TEntity>> query, CancellationToken _, QueryOptions _) =>
                               new(query(data.AsQueryable()).FirstOrDefault()));
        return repository;
    }

    private static async IAsyncEnumerable<TEntity> AsAsyncEnumerable<TEntity>(IEnumerable<TEntity> entities) {
        foreach (var entity in entities) {
            yield return entity;
        }

        await Task.CompletedTask;
    }

    private sealed class StandaloneProcess : ProcessDefinition
    {
        public StandaloneProcess() {
            this.Start().Go(Done);
            this.During(Done).End();
        }

        public UserTask Done { get; init; } = null!;
    }
}
