using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Handlers;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Push.Foundation.Integration.Tests.Fixtures;

internal static class PushSchedulingFixture
{
    internal static async Task<PushEndpoint> EnrollAsync(IServiceProvider services, string owner, string provider, string key, CancellationToken ct = default) {
        await using var scope = services.CreateAsyncScope();
        var executor = scope.ServiceProvider.GetRequiredService<IRequestExecutor>();
        var row = await executor.StartAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(
            new(owner, provider, key), scope.ServiceProvider, ct);
        if (row?.CanonicalName is not { } reference) throw new InvalidOperationException("Test enrollment failed.");
        return new(provider, reference, row.BindingVersion);
    }

    internal static void UseBindings(IServiceCollection services, params PushEndpoint[] bindings) =>
        UseBindings(services, bindings, _ => null);

    internal static void UseBindings(
        IServiceCollection services, PushEndpoint[] bindings, Func<PushEndpoint, TransportStatus?> check
    ) {
        var authority = new Mock<ISubscriptionTargets>(MockBehavior.Strict);
        authority.Setup(value => value.ResolveAsync(It.IsAny<FixedTarget>(), It.IsAny<ImmutableArray<string>>(), It.IsAny<CancellationToken>()))
                 .Returns((FixedTarget target, ImmutableArray<string> providers, CancellationToken _) => ValueTask.FromResult(
                     target.Endpoints.SelectMany(reference => bindings.Where(endpoint => endpoint.Reference == reference.Subscription
                                                                            && endpoint.Version == reference.BindingVersion
                                                                            && providers.Contains(endpoint.Provider))).ToImmutableArray()));
        authority.Setup(value => value.CheckAsync(It.IsAny<PushEndpoint>(), It.IsAny<PushTarget?>(), It.IsAny<CancellationToken>()))
                 .Returns((PushEndpoint endpoint, PushTarget? _, CancellationToken _) => ValueTask.FromResult(check(endpoint)));
        services.AddSingleton(authority.Object);
    }

    public sealed class ScheduleDbContext(DbContextOptions<ScheduleDbContext> options) : DbContext(options)
    {
        public DbSet<SchemataJob>          Jobs       => Set<SchemataJob>();
        public DbSet<SchemataJobExecution> Executions => Set<SchemataJobExecution>();
        public DbSet<SchemataPushSubscription> Subscriptions => Set<SchemataPushSubscription>();
    }

    internal sealed class WarningRecorder : ILogger<SendPushHandler>
    {
        public List<int> WarningIds { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
            if (logLevel == LogLevel.Warning) {
                WarningIds.Add(eventId.Id);
            }
        }
    }

    internal sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _now = utcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
        public void Set(DateTimeOffset value) => _now = value;
    }

    internal sealed class SqliteScheduleHarness : IAsyncDisposable
    {
        private readonly SqliteConnection                                  _connection;
        private readonly DefaultScheduler<SchemataJob, SchemataJobExecution> _scheduler;

        public ServiceProvider                                               Services   { get; }
        public JobExecutionDispatcher<SchemataJob, SchemataJobExecution>     Dispatcher { get; }

        private SqliteScheduleHarness(
            SqliteConnection                                               connection,
            ServiceProvider                                                services,
            DefaultScheduler<SchemataJob, SchemataJobExecution>            scheduler,
            JobExecutionDispatcher<SchemataJob, SchemataJobExecution>      dispatcher
        ) {
            _connection = connection;
            Services    = services;
            _scheduler  = scheduler;
            Dispatcher  = dispatcher;
        }

        public static Task<SqliteScheduleHarness> CreateAsync(DateTimeOffset now, Action<IServiceCollection>? configure = null) =>
            CreateAsync(new MutableTimeProvider(now), configure);

        public static async Task<SqliteScheduleHarness> CreateAsync(TimeProvider time, Action<IServiceCollection>? configure = null) {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var seq = 0;
            var subscriptionSeq = 0;

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(time);
            services.AddDbContextFactory<ScheduleDbContext>(opt => opt.UseSqlite(connection)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<SchemataJob, EfCoreRepository<ScheduleDbContext, SchemataJob>>();
            services.AddRepository<SchemataJobExecution, EfCoreRepository<ScheduleDbContext, SchemataJobExecution>>();
            services.AddRepository<SchemataPushSubscription, EfCoreRepository<ScheduleDbContext, SchemataPushSubscription>>();
            services.AddScoped<IUnitOfWork<ScheduleDbContext>, EfCoreUnitOfWork<ScheduleDbContext>>();

            var registry = new ResourceRegistry();
            registry.Add(new ResourceAttribute<SchemataJob>(), []);
            registry.Add(new ResourceAttribute<SchemataJobExecution>(), []);
            registry.Add(new ResourceAttribute<SchemataPushSubscription>(), []);
            services.AddSingleton(registry);
            services.AddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();

            var names = new Mock<IRepositoryAddAdvisor<SchemataJobExecution>>();
            names.Setup(v => v.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataJobExecution>>(),
                    It.IsAny<SchemataJobExecution>(), It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
                 .Callback<AdviceContext, IRepository<SchemataJobExecution>, SchemataJobExecution, MutationOptions, CancellationToken>(
                     (_, _, row, _, _) => row.Name ??= $"push-op-{++seq}")
                 .ReturnsAsync(AdviseResult.Continue);
            services.AddSingleton(names.Object);
            var subscriptionNames = new Mock<IRepositoryAddAdvisor<SchemataPushSubscription>>();
            subscriptionNames.Setup(advisor => advisor.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<IRepository<SchemataPushSubscription>>(),
                It.IsAny<SchemataPushSubscription>(), It.IsAny<MutationOptions>(), It.IsAny<CancellationToken>()))
                .Callback<AdviceContext, IRepository<SchemataPushSubscription>, SchemataPushSubscription, MutationOptions, CancellationToken>(
                    (_, _, row, _, _) => row.Name ??= $"push-subscription-{++subscriptionSeq}")
                .ReturnsAsync(AdviseResult.Continue);
            services.AddSingleton(subscriptionNames.Object);

            services.AddSchemataJsonSerializer(_ => { });
            services.AddSchemataScheduling();
            services.AddSchemataSchedulingRepositoryStore();
            services.AddSchemataPush();
            configure?.Invoke(services);

            var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope()) {
                await scope.ServiceProvider.GetRequiredService<ScheduleDbContext>().Database.EnsureCreatedAsync();
            }

            // Initialize scheduled job registry from SchemataSchedulingOptions.Jobs (includes AddScheduledJob<PushDispatchJob>()).
            var jobRegistry = provider.GetRequiredService<IScheduledJobRegistry>();
            var jobOptions  = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<SchemataSchedulingOptions>>().Value;
            jobRegistry.RegisterAll(jobOptions.Jobs.Select(j => j.JobType));

            var scheduler  = provider.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
            var dispatcher = provider.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
            await scheduler.StartAsync(CancellationToken.None);

            return new(connection, provider, scheduler, dispatcher);
        }

        public async ValueTask DisposeAsync() {
            await _scheduler.StopAsync(CancellationToken.None);
            await Services.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
