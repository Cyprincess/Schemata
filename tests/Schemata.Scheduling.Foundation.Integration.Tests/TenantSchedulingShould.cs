using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Features;
using Schemata.Tenancy.Foundation.Repository;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Schemata.TestFixtures;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class TenantSchedulingShould
{
    private const string SubjectKey = "application:subject";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Schedule_Slot_Is_Unique_In_Host_And_Each_Tenant_Partition(bool host) {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var clock = new FakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddDbContextFactory<TenantSchedulingDatabase>(options => options.UseSqlite(connection)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantSchedulingDatabase, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantSchedulingDatabase, SchemataTenantHost>>();
        services.AddRepository<TenantJob, EfCoreRepository<TenantSchedulingDatabase, TenantJob>>();
        services.AddRepository<TenantJobExecution, EfCoreRepository<TenantSchedulingDatabase, TenantJobExecution>>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TenantJob>, ResourceName<TenantJob>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TenantJobExecution>, ResourceName<TenantJobExecution>>());
        services.AddSchemataScheduling<TenantJob, TenantJobExecution>().AddSchemataSchedulingRepositoryStore<TenantJob, TenantJobExecution>();
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch().UseRepositories(builder => {
            builder.Services.AddSchedulingExecution<TenantJob, TenantJobExecution>();
            builder.Services.AddScoped<IJobExecutionStore<TenantJob, TenantJobExecution>, RepositoryJobExecutionStore<TenantJob, TenantJobExecution>>();
            builder.Services.AddTransient<IRepository<TenantJob>, EfCoreRepository<TenantSchedulingDatabase, TenantJob>>();
            builder.Services.AddTransient<IRepository<TenantJobExecution>, EfCoreRepository<TenantSchedulingDatabase, TenantJobExecution>>();
            builder.Services.AddScoped<IResourceMutation<TenantJob>, ResourceMutation<TenantJob>>();
            builder.Services.AddScoped<IResourceMutation<TenantJobExecution>, ResourceMutation<TenantJobExecution>>();
        });
        await using var root = services.BuildServiceProvider();
        var a = new SchemataTenant { Name = "a" };
        var b = new SchemataTenant { Name = "b" };
        await using (var setup = root.CreateAsyncScope()) {
            await setup.ServiceProvider.GetRequiredService<TenantSchedulingDatabase>().Database.EnsureCreatedAsync();
            var manager = setup.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            await manager.CreateAsync(a, default);
            await manager.CreateAsync(b, default);
        }

        var selected = host ? (Guid?)null : a.Uid;
        var scopes = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();
        var due = clock.GetUtcNow().UtcDateTime.AddMinutes(10);

        async Task<TenantJob> ScheduleAsync(Guid? tenant, DateTime next) {
            await using var scope = await scopes.CreateAsync(new(tenant));
            scope.ServiceProvider.GetRequiredService<IScheduledJobRegistry>().Register<NoopTenantJob>("probe-slot");
            var scheduler = scope.ServiceProvider.GetRequiredService<DefaultScheduler<TenantJob, TenantJobExecution>>();
            await scheduler.StartAsync(default);
            try {
                await scheduler.ScheduleAsync(new() {
                    Key = "same", JobKey = "probe-slot", State = JobState.Active,
                    ScheduleType = ScheduleType.OneTime, NextRunTime = next,
                }, default);
                var jobs = scope.ServiceProvider.GetRequiredService<IRepository<TenantJob>>();
                return Assert.Single(await jobs.ListAsync<TenantJob>(null).ToListAsync());
            } finally {
                await scheduler.StopAsync(default);
            }
        }

        var first = await ScheduleAsync(selected, due);
        var neighbor = await ScheduleAsync(b.Uid, due);
        var replacement = await ScheduleAsync(selected, due.AddMinutes(1));
        Assert.Equal(first.Uid, replacement.Uid);
        Assert.NotEqual(first.Uid, neighbor.Uid);

        await using var verification = root.CreateAsyncScope();
        var stored = await verification.ServiceProvider.GetRequiredService<TenantSchedulingDatabase>().Set<TenantJob>().ToListAsync();
        Assert.Equal(2, stored.Count);
        var selectedRow = Assert.Single(stored, row => row.TenantUid == selected);
        Assert.Equal((first.Uid, "same", (DateTime?)due.AddMinutes(1)), (selectedRow.Uid, selectedRow.Key, selectedRow.NextRunTime));
        var neighborRow = Assert.Single(stored, row => row.TenantUid == b.Uid);
        Assert.Equal((neighbor.Uid, "same", (DateTime?)due), (neighborRow.Uid, neighborRow.Key, neighborRow.NextRunTime));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tenant_Containers_Restore_And_Dispatch_Their_Own_Persisted_Executions(bool repositoriesFirst) {
        var clock = new FakeTimeProvider();
        var connectionString = $"Data Source=scheduling-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var probe = new Probe(clock);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock).AddSingleton(probe).AddScoped<ProbeJob>();
        services.AddDbContextFactory<TenantSchedulingDatabase>(options => options.UseSqlite(connectionString)
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantSchedulingDatabase, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantSchedulingDatabase, SchemataTenantHost>>();
        services.AddRepository<TenantJob, EfCoreRepository<TenantSchedulingDatabase, TenantJob>>();
        services.AddRepository<TenantJobExecution, EfCoreRepository<TenantSchedulingDatabase, TenantJobExecution>>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TenantJob>, ResourceName<TenantJob>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TenantJobExecution>, ResourceName<TenantJobExecution>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<TenantJobExecution>, Renewal>());
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        services.AddSingleton<IMessageExecutionScopeFactory>(provider =>
            new MessageExecutionScopeFactory(provider.GetRequiredService<IServiceScopeFactory>()));
        var tenancy = new SchemataTenancyBuilder<SchemataTenant>(services);
        if (repositoriesFirst) {
            tenancy.UseRepositories(ConfigureTenantRepositories).UseDispatch();
            services.AddSchemataScheduling<TenantJob, TenantJobExecution>();
        } else {
            services.AddSchemataScheduling<TenantJob, TenantJobExecution>();
            tenancy.UseDispatch().UseRepositories(ConfigureTenantRepositories);
        }
        services.AddSchemataSchedulingRepositoryStore<TenantJob, TenantJobExecution>();
        services.Configure<SchemataSchedulingOptions>(options => options.ExecutionLease = TimeSpan.FromSeconds(10));

        static void ConfigureTenantRepositories(TenantRepositoryBuilder<SchemataTenant> builder) {
            builder.Services.AddScoped<ProbeJob>();
            builder.Services.AddScoped<IScheduleStartupSource<TenantJob, TenantJobExecution>, ProbeStartupSource>();
            builder.Services.AddScoped<IJobLifecycleObserver, RecoveryObserver>();
            builder.Services.AddScoped<Disposal>();
            builder.Services.AddScoped<ExecutionIdentity>();
            builder.Services.AddScoped<IMessageContextPropagator, TenantProbePropagator>();
            builder.Services.AddScoped<IJobExecutionStore<TenantJob, TenantJobExecution>>(provider => {
                provider.GetRequiredService<Disposal>();
                return ActivatorUtilities.CreateInstance<RepositoryJobExecutionStore<TenantJob, TenantJobExecution>>(provider);
            });
            builder.Services.AddScoped<JobExecutionDispatcher<TenantJob, TenantJobExecution>>();
            builder.Services.AddSchedulingExecution<TenantJob, TenantJobExecution>();
            builder.Services.AddTransient<IRepository<TenantJob>, EfCoreRepository<TenantSchedulingDatabase, TenantJob>>();
            builder.Services.AddTransient<IRepository<TenantJobExecution>, EfCoreRepository<TenantSchedulingDatabase, TenantJobExecution>>();
            builder.Services.AddScoped<IResourceMutation<TenantJob>, ResourceMutation<TenantJob>>();
            builder.Services.AddScoped<IResourceMutation<TenantJobExecution>, ResourceMutation<TenantJobExecution>>();
        }

        await using var first = services.BuildServiceProvider();
        var a = new SchemataTenant { Name = "a" };
        var b = new SchemataTenant { Name = "b" };
        await using (var setup = first.CreateAsyncScope()) {
            await setup.ServiceProvider.GetRequiredService<TenantSchedulingDatabase>().Database.EnsureCreatedAsync();
            var manager = setup.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
            await manager.CreateAsync(a, default);
            await manager.CreateAsync(b, default);
        }
        var inbound = new MessageContext(new Dictionary<string, string?> {
            [TenancyConstants.Messaging.TenantIdKey] = a.Uid.ToString("D"),
        });
        var selected = await first.GetRequiredService<IMessageExecutionScopeRunner>().RunAsync(
            inbound, static (provider, _) => ValueTask.FromResult(provider.GetRequiredService<TenantIdentity>()));
        Assert.Equal(a.Uid, selected.Uid);

        var tenants = first.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();
        foreach (var tenant in new[] { a, b }) {
            await using var scope = await tenants.CreateAsync(new(tenant.Uid));
            var scheduler = scope.ServiceProvider.GetRequiredService<DefaultScheduler<TenantJob, TenantJobExecution>>();
            scope.ServiceProvider.GetRequiredService<IScheduledJobRegistry>().Register<ProbeJob>("probe");
            await scheduler.StartAsync(default);
            await scheduler.ScheduleAsync(new() {
                Key = "same", JobKey = "probe", State = JobState.Active,
                ScheduleType = ScheduleType.OneTime, NextRunTime = clock.GetUtcNow().UtcDateTime.AddMinutes(1),
            }, default);
            var rows = await scope.ServiceProvider.GetRequiredService<IRepository<TenantJob>>().ListAsync<TenantJob>(null).ToListAsync();
            Assert.Equal(tenant.Uid, Assert.Single(rows).TenantUid);
            await scheduler.StopAsync(default);
            await Assert.ThrowsAsync<FailedPreconditionException>(() => scheduler.ScheduleAsync(new() {
                Key = "after-stop", JobKey = "probe", State = JobState.Active,
                ScheduleType = ScheduleType.OneTime, NextRunTime = clock.GetUtcNow().UtcDateTime.AddMinutes(1),
            }, default));
            rows = await scope.ServiceProvider.GetRequiredService<IRepository<TenantJob>>().ListAsync<TenantJob>(null).ToListAsync();
            Assert.Equal("same", Assert.Single(rows).Key);
        }
        await first.DisposeAsync();
        probe.Rearmed.Clear();

        await using var restarted = services.BuildServiceProvider();
        restarted.GetRequiredService<IScheduledJobRegistry>().Register<ProbeJob>("probe");
        await using (var seed = restarted.CreateAsyncScope()) {
            var database = seed.ServiceProvider.GetRequiredService<TenantSchedulingDatabase>();
            var jobs = await database.Set<TenantJob>().ToListAsync();
            Assert.Equal(2, jobs.Count);
            foreach (var job in jobs) {
                var tenant = Assert.IsType<Guid>(job.TenantUid);
                var items = new Dictionary<string, string?>(job.MessageContext!) { [SubjectKey] = $"users/{tenant:D}" };
                if (tenant == a.Uid) items.Remove(TenancyConstants.Messaging.TenantIdKey);
                else items[TenancyConstants.Messaging.TenantIdKey] = a.Uid.ToString("D");
                job.MessageContext = items;
            }
            var executions = await database.Set<TenantJobExecution>().ToListAsync();
            Assert.Equal(2, executions.Count);
            database.RemoveRange(executions);
            await database.SaveChangesAsync();
        }
        tenants = restarted.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();
        foreach (var tenant in new[] { a, b }) {
            await using var scope = await tenants.CreateAsync(new(tenant.Uid));
            var registry = scope.ServiceProvider.GetRequiredService<IScheduledJobRegistry>();
            registry.Register<ProbeJob>("probe");
            var initializer = new SchedulingInitializer<TenantJob, TenantJobExecution>(
                scope.ServiceProvider.GetRequiredService<IScheduler<TenantJob, TenantJobExecution>>(),
                Microsoft.Extensions.Options.Options.Create(new SchemataSchedulingOptions { Jobs = { new(typeof(ProbeJob)) } }),
                scope.ServiceProvider, registry);
            await initializer.StartAsync(default);
            await initializer.StopAsync(default);
        }
        (Guid Tenant, string? Subject)[] notifications = [(a.Uid, $"users/{a.Uid:D}"), (b.Uid, $"users/{b.Uid:D}")];
        Assert.Equal(notifications.OrderBy(row => row.Tenant), probe.Rearmed.OrderBy(row => row.Tenant));
        await using (var scope = restarted.CreateAsyncScope()) {
            var database = scope.ServiceProvider.GetRequiredService<TenantSchedulingDatabase>();
            var pending = await database.Set<TenantJobExecution>().ToListAsync();
            Assert.Equal(2, pending.Count);
            foreach (var row in pending) {
                var tenant = Assert.IsType<Guid>(row.TenantUid);
                Assert.Equal(tenant.ToString("D"), row.MessageContext![TenancyConstants.Messaging.TenantIdKey]);
                Assert.Equal($"users/{tenant:D}", row.MessageContext[SubjectKey]);
                var otherTenant = tenant == a.Uid ? b.Uid : a.Uid;
                row.MessageContext = new(row.MessageContext) {
                    [TenancyConstants.Messaging.TenantIdKey] = otherTenant.ToString("D"),
                    [SubjectKey] = $"users/{tenant:D}",
                };
            }
            await database.SaveChangesAsync();
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        await restarted.GetRequiredService<JobExecutionDispatcher<TenantJob, TenantJobExecution>>().DispatchPendingAsync(default);
        Assert.Empty(probe.Bodies);
        await using (var ignored = restarted.CreateAsyncScope()) {
            var rows = await ignored.ServiceProvider.GetRequiredService<TenantSchedulingDatabase>().Set<TenantJobExecution>().ToListAsync();
            Assert.All(rows, row => Assert.Equal(ExecutionState.Pending, row.State));
        }
        foreach (var tenant in new[] { a, b }) {
            await using var scope = await tenants.CreateAsync(new(tenant.Uid));
            await scope.ServiceProvider.GetRequiredService<JobExecutionDispatcher<TenantJob, TenantJobExecution>>().DispatchPendingAsync(default);
        }
        Assert.Equal(new[] { a.Uid, b.Uid }.OrderBy(uid => uid), probe.Bodies.OrderBy(uid => uid));
        await using (var verify = restarted.CreateAsyncScope()) {
            var database = verify.ServiceProvider.GetRequiredService<TenantSchedulingDatabase>();
            var executions = await database.Set<TenantJobExecution>().ToListAsync();
            Assert.Equal(2, executions.Count);
            Assert.All(executions, execution => {
                Assert.Equal(ExecutionState.Succeeded, execution.State);
                Assert.Null(execution.LeaseExpireTime);
                var tenant = Assert.IsType<Guid>(execution.TenantUid);
                Assert.NotNull(execution.MessageContext);
                Assert.NotEmpty(execution.MessageContext);
                var otherTenant = tenant == a.Uid ? b.Uid : a.Uid;
                Assert.Equal(otherTenant.ToString("D"), execution.MessageContext[TenancyConstants.Messaging.TenantIdKey]);
                Assert.Equal(tenant.ToString("D"), execution.MessageContext["custom.tenant-probe"]);
                Assert.Equal($"users/{tenant:D}", probe.RenewedSubjects[tenant]);
                Assert.Equal($"users/{tenant:D}", probe.SettledSubjects[tenant]);
            });
            Assert.All(await database.Set<TenantJob>().ToListAsync(), job => Assert.Equal(JobState.Completed, job.State));
        }
        Assert.Contains(a.Uid, probe.Disposals);
        Assert.Contains(b.Uid, probe.Disposals);
    }

    [Fact]
    public async Task Tenant_Root_Uses_Host_Transport_While_Nested_Execution_Trigger_Commits_Independently_For_That_Tenant() {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var schedulingDbPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tenant-sched-{Guid.NewGuid():N}.db");
        var businessDbPath   = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tenant-biz-{Guid.NewGuid():N}.db");
        var observed         = new ConcurrentQueue<(string RequestType, Guid? TenantUid)>();

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(observed);
        services.AddDbContextFactory<TenantSchedulingDatabase>(options => options.UseSqlite($"Data Source={schedulingDbPath}")
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddDbContextFactory<TenantBusinessDatabase>(options => options.UseSqlite($"Data Source={businessDbPath}")
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SchemataTenant, EfCoreRepository<TenantSchedulingDatabase, SchemataTenant>>();
        services.AddRepository<SchemataTenantHost, EfCoreRepository<TenantSchedulingDatabase, SchemataTenantHost>>();
        services.AddRepository<TenantJob, EfCoreRepository<TenantSchedulingDatabase, TenantJob>>();
        services.AddRepository<TenantJobExecution, EfCoreRepository<TenantSchedulingDatabase, TenantJobExecution>>();
        services.AddRepository<TenantBusinessRecord, EfCoreRepository<TenantBusinessDatabase, TenantBusinessRecord>>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TenantJob>, ResourceName<TenantJob>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TenantJobExecution>, ResourceName<TenantJobExecution>>());
        services.AddSchemataScheduling<TenantJob, TenantJobExecution>().AddSchemataSchedulingRepositoryStore<TenantJob, TenantJobExecution>();
        services.AddScoped<IRequestDispatcher>(sp => new RecordingHostDispatcher(sp, observed));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IRequestDispatcherScopeFactory, RecordingHostDispatcherFactory>());
        new SchemataTenancyFeature<SchemataTenantManager<SchemataTenant, SchemataTenantHost>, SchemataTenant, SchemataTenantHost>()
            .ConfigureServices(services, new(), new(), new ConfigurationBuilder().Build(), null!);
        new SchemataTenancyBuilder<SchemataTenant>(services).UseDispatch().UseRepositories(builder => {
            builder.Services.AddSchedulingExecution<TenantJob, TenantJobExecution>();
            builder.Services.AddScoped<IJobExecutionStore<TenantJob, TenantJobExecution>, RepositoryJobExecutionStore<TenantJob, TenantJobExecution>>();
            builder.Services.AddTransient<IRepository<TenantJob>, EfCoreRepository<TenantSchedulingDatabase, TenantJob>>();
            builder.Services.AddTransient<IRepository<TenantJobExecution>, EfCoreRepository<TenantSchedulingDatabase, TenantJobExecution>>();
            builder.Services.AddTransient<IRepository<TenantBusinessRecord>, EfCoreRepository<TenantBusinessDatabase, TenantBusinessRecord>>();
            builder.Services.AddScoped<IResourceMutation<TenantJob>, ResourceMutation<TenantJob>>();
            builder.Services.AddScoped<IResourceMutation<TenantJobExecution>, ResourceMutation<TenantJobExecution>>();
            builder.Services.AddScoped<IRequestHandler<NestedTenantTriggerCommand, TenantJobExecution>, NestedTenantTriggerHandler>();
        });

        await using var root = services.BuildServiceProvider();
        try {
            var tenantA = new SchemataTenant { Name = "tenant-a" };
            var tenantB = new SchemataTenant { Name = "tenant-b" };
            await using (var setup = root.CreateAsyncScope()) {
                await setup.ServiceProvider.GetRequiredService<TenantSchedulingDatabase>().Database.EnsureCreatedAsync();
                await setup.ServiceProvider.GetRequiredService<TenantBusinessDatabase>().Database.EnsureCreatedAsync();
                var manager = setup.ServiceProvider.GetRequiredService<ITenantManager<SchemataTenant>>();
                await manager.CreateAsync(tenantA, default);
                await manager.CreateAsync(tenantB, default);
            }

            var tenants = root.GetRequiredService<ITenantServiceScopeFactory<SchemataTenant>>();
            var due = new DateTime(2026, 6, 2, 10, 0, 0, DateTimeKind.Utc);
            var uid = Guid.NewGuid();

            await using (var scopeA = await tenants.CreateAsync(new(tenantA.Uid))) {
                scopeA.ServiceProvider.GetRequiredService<IScheduledJobRegistry>().Register<NoopTenantJob>("tenant.noop");
                var schedulerA = scopeA.ServiceProvider.GetRequiredService<IScheduler<TenantJob, TenantJobExecution>>();
                await schedulerA.StartAsync(default);

                // Root call from the tenant uses the host-selected transport (RecordingHostDispatcher).
                var dispatcherA = scopeA.ServiceProvider.GetRequiredService<IRequestDispatcher>();
                var execution = await dispatcherA.SendAsync<NestedTenantTriggerCommand, TenantJobExecution>(
                    new(uid, due), default);

                Assert.Equal(uid, execution.Uid);
                Assert.Equal(tenantA.Uid, execution.TenantUid);
                Assert.Equal(due, execution.StartTime);
                Assert.Equal("tenant.noop", execution.JobKey);
                await schedulerA.StopAsync(default);
            }

            // Only the root NestedTenantTriggerCommand crossed the host transport; the nested
            // TriggerAsync<NoopTenantJob>(context, advice, ct) ran via local IRequestExecutor.
            var transportCall = Assert.Single(observed);
            Assert.Equal(nameof(NestedTenantTriggerCommand), transportCall.RequestType);
            Assert.Equal(tenantA.Uid, transportCall.TenantUid);

            await using (var verify = root.CreateAsyncScope()) {
                var biz = verify.ServiceProvider.GetRequiredService<TenantBusinessDatabase>();
                Assert.Empty(await biz.Records.ToListAsync());

                var db = verify.ServiceProvider.GetRequiredService<TenantSchedulingDatabase>();
                var persisted = Assert.Single(await db.Set<TenantJobExecution>().ToListAsync());
                Assert.Equal(uid, persisted.Uid);
                Assert.Equal(tenantA.Uid, persisted.TenantUid);
                Assert.Equal(due, persisted.StartTime);
                Assert.Equal("tenant.noop", persisted.JobKey);
                Assert.Equal(ExecutionState.Pending, persisted.State);
                Assert.NotNull(persisted.Variables);
                Assert.Equal("lower", persisted.Variables["k"]);
                Assert.Equal("upper", persisted.Variables["K"]);
            }

            await using (var scopeB = await tenants.CreateAsync(new(tenantB.Uid))) {
                var rowsB = await scopeB.ServiceProvider.GetRequiredService<IRepository<TenantJobExecution>>()
                    .ListAsync<TenantJobExecution>(null).ToListAsync();
                Assert.Empty(rowsB);
            }
        } finally {
            await root.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (System.IO.File.Exists(schedulingDbPath)) System.IO.File.Delete(schedulingDbPath);
            if (System.IO.File.Exists(businessDbPath)) System.IO.File.Delete(businessDbPath);
        }
    }

    public sealed record NestedTenantTriggerCommand(Guid ExecutionUid, DateTime DueUtc) : ICommand<TenantJobExecution>;

    public sealed class NoopTenantJob : IScheduledJob
    {
        public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class NestedTenantTriggerHandler(
        IScheduler<TenantJob, TenantJobExecution> scheduler,
        IRepository<TenantBusinessRecord>         business
    ) : IRequestHandler<NestedTenantTriggerCommand, TenantJobExecution>
    {
        public async Task<TenantJobExecution> HandleAsync(
            NestedTenantTriggerCommand request,
            AdviceContext              context,
            CancellationToken          ct = default
        ) {
            await using var tx = business.Begin();
            await business.AddAsync(new TenantBusinessRecord { Uid = Guid.NewGuid(), Label = "aborted" }, ct);
            var jobContext = new JobContext {
                Job          = "jobs/nested-tenant",
                ExecutionUid = request.ExecutionUid,
                StartTime    = request.DueUtc,
                Variables    = new Dictionary<string, string?> { ["k"] = "lower", ["K"] = "upper" },
            };
            var execution = await scheduler.TriggerAsync<NoopTenantJob>(jobContext, context, ct);
            await tx.RollbackAsync(ct);
            return Assert.IsType<TenantJobExecution>(execution);
        }
    }

    private sealed class RecordingHostDispatcher(
        IServiceProvider                                      services,
        ConcurrentQueue<(string RequestType, Guid? TenantUid)> observed
    ) : IRequestDispatcher
    {
        public Task<TResponse> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
            where TRequest : IRequest<TResponse> {
            var tenantUid = services.GetService(typeof(TenantIdentity)) is TenantIdentity id ? id.Uid : null;
            observed.Enqueue((typeof(TRequest).Name, tenantUid));
            return services.GetRequiredService<IRequestExecutor>().StartAsync<TRequest, TResponse>(request, services, ct);
        }
    }

    private sealed class RecordingHostDispatcherFactory(
        ConcurrentQueue<(string RequestType, Guid? TenantUid)> observed
    ) : IRequestDispatcherScopeFactory
    {
        public bool Matches(object hostInstance) => hostInstance is RecordingHostDispatcher;
        public IRequestDispatcher Create(IServiceProvider scope) => new RecordingHostDispatcher(scope, observed);
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("TenantBusinessRecords")]
    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    public sealed class TenantBusinessRecord : IIdentifier
    {
        public Guid Uid { get; set; }
        public string? Label { get; set; }
    }

    public sealed class TenantBusinessDatabase(DbContextOptions<TenantBusinessDatabase> options) : DbContext(options)
    {
        public DbSet<TenantBusinessRecord> Records { get; set; } = null!;
    }

    public sealed class Probe(FakeTimeProvider clock)
    {
        public ConcurrentQueue<(Guid Tenant, string? Subject)> Rearmed { get; } = new();
        public FakeTimeProvider Clock { get; } = clock;
        public ConcurrentDictionary<Guid, int> LeaseWrites { get; } = new();
        public ConcurrentDictionary<Guid, string?> RenewedSubjects { get; } = new();
        public ConcurrentDictionary<Guid, string?> SettledSubjects { get; } = new();
        public ConcurrentBag<Guid> Bodies { get; } = new();
        public ConcurrentBag<Guid?> Disposals { get; } = new();
        public Channel<Guid> Heartbeats { get; } = Channel.CreateUnbounded<Guid>();
    }
    public sealed class Disposal(Probe probe, TenantIdentity identity) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() {
            probe.Disposals.Add(identity.Uid);
            return ValueTask.CompletedTask;
        }
    }

    public sealed class ProbeJob(Probe probe, TenantIdentity identity) : IScheduledJob
    {
        public async Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
            if (identity.Uid is not { } uid) throw new InvalidOperationException("A tenant execution identity is required.");
            Assert.Equal(uid, Assert.IsType<TenantJobExecution>(context.Execution).TenantUid);
            probe.Clock.Advance(TimeSpan.FromSeconds(6));
            Assert.Equal(uid, await probe.Heartbeats.Reader.ReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(uid, identity.Uid);
            probe.Bodies.Add(uid);
        }
    }
    public sealed class Renewal(Probe probe) : IRepositoryUpdateAdvisor<TenantJobExecution>
    {
        public int Order => int.MaxValue;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<TenantJobExecution> repository,
            TenantJobExecution entity, MutationOptions options, CancellationToken ct) {
            var tenant = Assert.IsType<Guid>(entity.TenantUid);
            Assert.Equal(tenant, context.ServiceProvider.GetRequiredService<TenantIdentity>().Uid);
            if (entity.State == ExecutionState.Running && entity.LeaseExpireTime is not null) {
                var count = probe.LeaseWrites.AddOrUpdate(tenant, 1, (_, count) => count + 1);
                if (count == 2) {
                    probe.RenewedSubjects[tenant] = context.ServiceProvider.GetRequiredService<ExecutionIdentity>().Subject;
                    probe.Heartbeats.Writer.TryWrite(tenant);
                }
            } else if (entity.State == ExecutionState.Succeeded) {
                probe.SettledSubjects[tenant] = context.ServiceProvider.GetRequiredService<ExecutionIdentity>().Subject;
            }
            return Task.FromResult(AdviseResult.Continue);
        }
    }
    private sealed class RecoveryObserver(Probe probe, TenantIdentity tenant, ExecutionIdentity identity) : IJobLifecycleObserver
    {
        public Task OnScheduledAsync(SchemataJob job, CancellationToken ct) {
            probe.Rearmed.Enqueue((Assert.IsType<Guid>(tenant.Uid), identity.Subject));
            return Task.CompletedTask;
        }

        public Task OnUnscheduledAsync(SchemataJob job, CancellationToken ct) => Task.CompletedTask;
        public Task OnTriggeredAsync(SchemataJob job, JobContext context, CancellationToken ct) => Task.CompletedTask;
        public Task OnSucceededAsync(SchemataJob job, JobContext context, CancellationToken ct) => Task.CompletedTask;
        public Task OnFailedAsync(SchemataJob job, JobContext context, Exception exception, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class ProbeStartupSource(TimeProvider clock) : IScheduleStartupSource<TenantJob, TenantJobExecution>
    {
        public async IAsyncEnumerable<ScheduleDeclaration<TenantJob>> ListAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default
        ) {
            ct.ThrowIfCancellationRequested();
            yield return new(new() {
                Key = "same", JobKey = "probe", State = JobState.Active,
                ScheduleType = ScheduleType.OneTime, NextRunTime = clock.GetUtcNow().UtcDateTime.AddMinutes(1),
            }, new Dictionary<string, string?>());
            await Task.CompletedTask;
        }
    }

    public sealed class ExecutionIdentity    {
        public string? Subject { get; set; }
    }

    public sealed class TenantProbePropagator(SchemataTenant tenant) : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            items["custom.tenant-probe"] = tenant.Uid.ToString("D");
            items[SubjectKey] = source.GetRequiredService<ExecutionIdentity>().Subject;
        }

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            if (items.TryGetValue("custom.tenant-probe", out var value)) Assert.Equal(tenant.Uid.ToString("D"), value);
            target.GetRequiredService<ExecutionIdentity>().Subject = items.GetValueOrDefault(SubjectKey);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ResourceName<T> : IRepositoryAddAdvisor<T> where T : class, IIdentifier, ICanonicalName
    {
        public int Order => AdviceAddCanonicalName.DefaultOrder - 1;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<T> repository, T entity, MutationOptions options, CancellationToken ct) {
            entity.Name ??= entity.Uid.ToString("N");
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
