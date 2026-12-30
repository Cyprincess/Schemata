using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Event.Foundation.Entities;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Foundation.Integration.Tests.Fixtures;

public sealed class EfCoreFlowFixture : IAsyncLifetime, IFlowIntegrationFixture
{
    private readonly string _dbPath = $"{Guid.NewGuid():n}.db";
    private readonly string _effectsDbPath = $"{Guid.NewGuid():n}.db";

    private ServiceProvider? _root;

    public SchemataFlowOptions FlowOptions { get; } = new();

    internal Action<IServiceCollection>? ConfigureBeforeFlow { get; init; }
    public Action<IServiceCollection>? ConfigureServices { get; init; }

    /// <summary>
    ///     The catch kinds the fixture's registered <see cref="IFlowCatchHandler" /> answers for. A test
    ///     mutates this to simulate activating or omitting a bridge, which DI registration alone cannot
    ///     express once the container is built.
    /// </summary>
    public HashSet<FlowCatchKind> CatchKinds { get; } = [];

    /// <summary>
    ///     Canonical names whose transition the fixture's <see cref="IFlowCatchHandler" /> fails.
    ///     Arming runs inside the transition's unit of work, so throwing there rolls the delivery
    ///     back — which is how a test makes one broadcast target fail while its siblings commit.
    /// </summary>
    public HashSet<string> FailingProcesses { get; } = [];

    #region IAsyncLifetime Members

    public async Task InitializeAsync() {
        var services = new ServiceCollection();
        services.AddDbContextFactory<TestDbContext>(options => options.UseSqlite($"Data Source={_dbPath}")
                                                               .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<Order, EfCoreRepository<TestDbContext, Order>>();
        services.AddDbContextFactory<EffectDbContext>(options => options.UseSqlite($"Data Source={_effectsDbPath}")
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataFlowEffectIntent, EfCoreRepository<EffectDbContext, SchemataFlowEffectIntent>>();
        services.AddRepository<SchemataEventSubscription, EfCoreRepository<TestDbContext, SchemataEventSubscription>>();
        services.AddRepository<SchemataProcess, EfCoreRepository<TestDbContext, SchemataProcess>>();
        services.AddRepository<SchemataProcessToken, EfCoreRepository<TestDbContext, SchemataProcessToken>>();
        services.AddRepository<SchemataProcessTransition, EfCoreRepository<TestDbContext, SchemataProcessTransition>>();
        services.AddRepository<SchemataProcessSource, EfCoreRepository<TestDbContext, SchemataProcessSource>>();
        services.AddRepository<SchemataProcessCompensation, EfCoreRepository<TestDbContext, SchemataProcessCompensation>>();
        services.AddRepository<SchemataProcessParticipant, EfCoreRepository<TestDbContext, SchemataProcessParticipant>>();
        services.AddScoped<IUnitOfWork<TestDbContext>, EfCoreUnitOfWork<TestDbContext>>();
        FlowFixtureServices.AddResourceTypeResolver(
            services, typeof(Order), typeof(SchemataProcess), typeof(SchemataProcessToken), typeof(SchemataEventSubscription));
        ConfigureBeforeFlow?.Invoke(services);
        FlowFixtureServices.AddFlowServices(services);
        services.AddSingleton<StampCaptureObserver>();
        services.AddSingleton<IProcessLifecycleObserver>(provider => provider.GetRequiredService<StampCaptureObserver>());
        services.AddSingleton<IOptions<SchemataFlowOptions>>(Options.Create(FlowOptions));
        ConfigureServices?.Invoke(services);

        var catches = new Mock<IFlowCatchHandler>();
        catches.Setup(handler => handler.Handles(It.IsAny<FlowCatchKind>()))
               .Returns<FlowCatchKind>(CatchKinds.Contains);
        catches.Setup(handler => handler.ArmAsync(
                                     It.IsAny<FlowTransitionContext>(),
                                     It.IsAny<CancellationToken>()))
               .Returns((FlowTransitionContext context, CancellationToken _) => {
                   var name = context.Snapshot.Process.CanonicalName;
                   return name is not null && FailingProcesses.Contains(name)
                       ? ValueTask.FromException(new InvalidOperationException($"Injected transition failure for '{name}'."))
                       : ValueTask.CompletedTask;
               });
        services.AddSingleton(catches.Object);

        _root = services.BuildServiceProvider();

        using (var scope = _root.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await db.Database.EnsureCreatedAsync();
            await scope.ServiceProvider.GetRequiredService<EffectDbContext>().Database.EnsureCreatedAsync();
        }

        await FlowFixtureServices.RegisterProcessesAsync(_root);
    }

    public async Task DisposeAsync() {
        if (_root is not null) {
            using var scope = _root.CreateScope();
            var       db    = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            await db.Database.EnsureDeletedAsync();
            await scope.ServiceProvider.GetRequiredService<EffectDbContext>().Database.EnsureDeletedAsync();
            await _root.DisposeAsync();
        }

        if (File.Exists(_dbPath)) {
            File.Delete(_dbPath);
        }
    }

    #endregion

    public IServiceScope CreateScope() { return _root!.CreateScope(); }

    private sealed class EffectDbContext(DbContextOptions<EffectDbContext> options) : DbContext(options)
    {
        public DbSet<SchemataFlowEffectIntent> EffectIntents { get; set; } = null!;
    }
}
