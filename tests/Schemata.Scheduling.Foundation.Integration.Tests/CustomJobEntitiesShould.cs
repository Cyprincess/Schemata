using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Core;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Dispatch;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Foundation.Integration.Tests.Fixtures;
using Schemata.Tests.SchedulingTransport;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public class CustomJobEntitiesShould
{
    [Fact]
    public async Task EfCore_Persists_Triggers_And_Queries_Host_Defined_Job_Entities() {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var clock = new MutableClock(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var probe = new CustomProbeJob();

        await using var root = await BuildEfHostAsync(connection, clock, probe);

        try {
            var scheduler = root.GetRequiredService<IScheduler<MyJob, MyExecution>>();
            var operations = root.GetRequiredService<IOperationService>();
            var dispatcher = root.GetRequiredService<JobExecutionDispatcher<MyJob, MyExecution>>();
            root.GetRequiredService<IScheduledJobRegistry>().Register<CustomProbeJob>(CustomProbeJob.JobKey);
            await scheduler.StartAsync(CancellationToken.None);

            var scheduled = new MyJob {
                Name         = "custom-run",
                JobKey       = CustomProbeJob.JobKey,
                ScheduleType = ScheduleType.OneTime,
                State        = JobState.Active,
                NextRunTime  = clock.Now.AddSeconds(-1),
            };
            await scheduler.ScheduleAsync(scheduled, CancellationToken.None);
            await dispatcher.DispatchPendingAsync(CancellationToken.None);

            Assert.Single(probe.Runs);

            await using (var scope = root.CreateAsyncScope()) {
                var jobs = scope.ServiceProvider.GetRequiredService<IRepository<MyJob>>();
                var stored = await jobs.FirstOrDefaultAsync(q => q.Where(row => row.Name == "custom-run"), CancellationToken.None);
                Assert.IsType<MyJob>(stored);
                Assert.False(string.IsNullOrWhiteSpace(stored!.CanonicalName));
                Assert.Equal(JobState.Completed, stored!.State);

                var executions = scope.ServiceProvider.GetRequiredService<IRepository<MyExecution>>();
                var execution = await executions.FirstOrDefaultAsync(
                    q => q.Where(row => row.JobKey == CustomProbeJob.JobKey), CancellationToken.None);
                Assert.IsType<MyExecution>(execution);
                Assert.Equal(ExecutionState.Succeeded, execution!.State);
            }

            var triggered = await scheduler.TriggerAsync<CustomProbeJob>(new() { Job = "jobs/custom-trigger" }, CancellationToken.None);
            Assert.IsType<MyExecution>(triggered);
            Assert.Equal(ExecutionState.Pending, triggered.State);

            await dispatcher.DispatchPendingAsync(CancellationToken.None);
            Assert.Equal(2, probe.Runs.Count);

            var operationName = Assert.IsType<string>(triggered.CanonicalName);
            var operation = await operations.GetAsync(operationName);
            Assert.Equal(operationName, operation.CanonicalName);
            Assert.Equal("jobs/custom-trigger", operation.Metadata?.Job);
            Assert.True(operation.Done);
            Assert.Null(operation.Error);

            await using (var scope = root.CreateAsyncScope()) {
                var executions = scope.ServiceProvider.GetRequiredService<IRepository<MyExecution>>();
                var settled = await executions.FirstOrDefaultAsync(
                    q => q.Where(row => row.CanonicalName == triggered.CanonicalName), CancellationToken.None);
                Assert.IsType<MyExecution>(settled);
                Assert.Equal(ExecutionState.Succeeded, settled!.State);
                Assert.Equal(2, (await executions.ListAsync<MyExecution>(null, CancellationToken.None).ToListAsync(CancellationToken.None)).Count);
            }

            await scheduler.StopAsync(CancellationToken.None);
        } finally {
            await root.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task EfCore_Execution_State_Seam_Reads_Host_Defined_Execution_Without_Default_Repository() {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var clock = new MutableClock(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var probe = new CustomProbeJob();

        await using var root = await BuildEfHostAsync(connection, clock, probe);

        try {
            var cancelled = Guid.NewGuid();
            var running   = Guid.NewGuid();
            await using (var scope = root.CreateAsyncScope()) {
                var executions = scope.ServiceProvider.GetRequiredService<IRepository<MyExecution>>();
                await executions.AddAsync(new MyExecution {
                    Uid       = cancelled,
                    JobKey    = CustomProbeJob.JobKey,
                    State     = ExecutionState.Cancelled,
                    StartTime = clock.Now,
                });
                await executions.AddAsync(new MyExecution {
                    Uid       = running,
                    JobKey    = CustomProbeJob.JobKey,
                    State     = ExecutionState.Running,
                    StartTime = clock.Now,
                });
                await executions.CommitAsync();
            }

            Assert.Null(root.GetService<IRepository<SchemataJobExecution>>());

            var state   = root.GetRequiredService<IJobExecutionState>();
            var message = new MessageContext(new Dictionary<string, string?>());

            Assert.True(await state.IsCancelledAsync(cancelled, message));
            Assert.False(await state.IsCancelledAsync(running, message));
        } finally {
            await root.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    [Fact]
    public async Task LinqToDb_Persists_Triggers_And_Queries_Host_Defined_Job_Entities() {
        var dbPath = $"{Guid.NewGuid():n}.db";
        var schema = new MappingSchema();
        schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
        var options = new DataOptions().UseSQLite($"Data Source={dbPath}").UseMappingSchema(schema);
        var clock = new MutableClock(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var probe = new CustomProbeJob();
        var services = new ServiceCollection();
        services.TryAddScoped(_ => new SchedulingDataConnection(options));
        services.TryAddSingleton<Func<SchedulingDataConnection>>(_ => () => new(options));
        services.AddRepository<MyJob, LinqToDbRepository<SchedulingDataConnection, MyJob>>();
        services.AddRepository<MyExecution, LinqToDbRepository<SchedulingDataConnection, MyExecution>>();
        SchedulingTestResources.AddResourceTypeResolver(services, typeof(MyJob), typeof(MyExecution));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<MyJob>, AdviceAddResourceName<MyJob>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<MyExecution>, AdviceAddResourceName<MyExecution>>());
        services.AddScoped<IUnitOfWork<SchedulingDataConnection>, LinqToDbUnitOfWork<SchedulingDataConnection>>();
        services.AddSingleton<TimeProvider>(clock);

        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseScheduling<MyJob, MyExecution>().WithJob<CustomProbeJob>();
        builder.Invoke(services);
        services.AddSchemataSchedulingRepositoryStore<MyJob, MyExecution>();
        services.AddSingleton(probe);

        await using var root = services.BuildServiceProvider();
        using (var scope = root.CreateScope()) {
            var connection = scope.ServiceProvider.GetRequiredService<SchedulingDataConnection>();
            LinqToDbSchedulingFixture.CreateTable<MyJob>(connection);
            LinqToDbSchedulingFixture.CreateTable<MyExecution>(connection);
        }

        try {
            var scheduler = root.GetRequiredService<IScheduler<MyJob, MyExecution>>();
            var dispatcher = root.GetRequiredService<JobExecutionDispatcher<MyJob, MyExecution>>();
            root.GetRequiredService<IScheduledJobRegistry>().Register<CustomProbeJob>(CustomProbeJob.JobKey);
            await scheduler.StartAsync(CancellationToken.None);

            var scheduled = new MyJob {
                Name         = "custom-linq",
                JobKey       = CustomProbeJob.JobKey,
                ScheduleType = ScheduleType.OneTime,
                State        = JobState.Active,
                NextRunTime  = clock.Now.AddSeconds(-1),
            };
            await scheduler.ScheduleAsync(scheduled, CancellationToken.None);
            await dispatcher.DispatchPendingAsync(CancellationToken.None);

            Assert.Single(probe.Runs);

            var triggered = await scheduler.TriggerAsync<CustomProbeJob>(new() { Job = "jobs/custom-linq-trigger" }, CancellationToken.None);
            Assert.IsType<MyExecution>(triggered);
            await dispatcher.DispatchPendingAsync(CancellationToken.None);
            Assert.Equal(2, probe.Runs.Count);

            await using (var scope = root.CreateAsyncScope()) {
                var jobs = scope.ServiceProvider.GetRequiredService<IRepository<MyJob>>();
                var stored = await jobs.FirstOrDefaultAsync(q => q.Where(row => row.Name == "custom-linq"), CancellationToken.None);
                Assert.IsType<MyJob>(stored);
                Assert.Equal(JobState.Completed, stored!.State);

                var executions = scope.ServiceProvider.GetRequiredService<IRepository<MyExecution>>();
                var settled = await executions.FirstOrDefaultAsync(
                    q => q.Where(row => row.CanonicalName == triggered.CanonicalName), CancellationToken.None);
                Assert.IsType<MyExecution>(settled);
                Assert.Equal(ExecutionState.Succeeded, settled!.State);
            }

            await scheduler.StopAsync(CancellationToken.None);
        } finally {
            await root.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) {
                File.Delete(dbPath);
            }
        }
    }

    [Fact]
    public async Task Nested_Trigger_Commits_Independently_Without_Using_The_Public_Dispatcher() {
        var schedulingDbPath = Path.Combine(Path.GetTempPath(), $"schemata-nested-sched-{Guid.NewGuid():N}.db");
        var businessDbPath   = Path.Combine(Path.GetTempPath(), $"schemata-nested-biz-{Guid.NewGuid():N}.db");
        var clock            = new MutableClock(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var probe            = new CustomProbeJob();
        var outbound         = new StrictOutboundDispatcher();

        var services = new ServiceCollection();
        services.AddDbContextFactory<CustomSchedulingDbContext>(options => options
                     .UseSqlite($"Data Source={schedulingDbPath}")
                     .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddDbContextFactory<BusinessDbContext>(options => options
                     .UseSqlite($"Data Source={businessDbPath}")
                     .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<MyJob, EfCoreRepository<CustomSchedulingDbContext, MyJob>>();
        services.AddRepository<MyExecution, EfCoreRepository<CustomSchedulingDbContext, MyExecution>>();
        services.AddRepository<BusinessRecord, EfCoreRepository<BusinessDbContext, BusinessRecord>>();
        SchedulingTestResources.AddResourceTypeResolver(services, typeof(MyJob), typeof(MyExecution));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<MyJob>, AdviceAddResourceName<MyJob>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<MyExecution>, AdviceAddResourceName<MyExecution>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<MyExecution>, StampTenantTagAdvisor>());
        services.AddScoped<IUnitOfWork<CustomSchedulingDbContext>, EfCoreUnitOfWork<CustomSchedulingDbContext>>();
        services.AddScoped<IUnitOfWork<BusinessDbContext>, EfCoreUnitOfWork<BusinessDbContext>>();
        services.AddSingleton<TimeProvider>(clock);

        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseScheduling<MyJob, MyExecution>().WithJob<CustomProbeJob>();
        builder.Invoke(services);
        services.AddSchemataSchedulingRepositoryStore<MyJob, MyExecution>();
        services.AddSingleton(probe);
        services.AddSingleton<IRequestDispatcher>(outbound);

        await using var root = services.BuildServiceProvider();
        try {
            await using (var init = root.CreateAsyncScope()) {
                await init.ServiceProvider.GetRequiredService<CustomSchedulingDbContext>().Database.EnsureCreatedAsync();
                await init.ServiceProvider.GetRequiredService<BusinessDbContext>().Database.EnsureCreatedAsync();
            }

            var scheduler = root.GetRequiredService<IScheduler<MyJob, MyExecution>>();
            await scheduler.StartAsync(CancellationToken.None);

            var uid = Guid.NewGuid();
            var due = new DateTime(2026, 1, 2, 12, 30, 0, DateTimeKind.Utc);
            var jobContext = new JobContext {
                Job          = "jobs/custom-nested",
                Subject      = "orders/42",
                ExecutionUid = uid,
                StartTime    = due,
                Method       = "export",
                ArgsJson     = """{"order":42}""",
                Variables    = new Dictionary<string, string?> { ["key"] = "lower", ["Key"] = "upper" },
            };

            MyExecution returned;
            await using (var workScope = root.CreateAsyncScope()) {
                var business = workScope.ServiceProvider.GetRequiredService<IRepository<BusinessRecord>>();
                await using var businessTx = business.Begin();
                await business.AddAsync(new BusinessRecord { Uid = Guid.NewGuid(), Code = "rolled-back" });

                var advice = new AdviceContext(workScope.ServiceProvider);
                returned = Assert.IsType<MyExecution>(
                    await scheduler.TriggerAsync<CustomProbeJob>(jobContext, advice, CancellationToken.None));

                await businessTx.RollbackAsync();
            }

            Assert.Equal(0, outbound.Calls);
            Assert.Equal(uid, returned.Uid);
            Assert.Equal(uid, jobContext.ExecutionUid);
            Assert.Equal(CustomProbeJob.JobKey, jobContext.JobKey);
            Assert.Equal(due, jobContext.StartTime);
            Assert.Same(returned, jobContext.Execution);

            await using (var verify = root.CreateAsyncScope()) {
                var business = verify.ServiceProvider.GetRequiredService<IRepository<BusinessRecord>>();
                Assert.Empty(await business.ListAsync<BusinessRecord>(null).ToListAsync());

                var executions = verify.ServiceProvider.GetRequiredService<IRepository<MyExecution>>();
                var stored = await executions.FirstOrDefaultAsync(
                    q => q.Where(row => row.Uid == uid), CancellationToken.None, new(IgnoreCache: true));
                Assert.NotNull(stored);
                Assert.Equal(uid, stored.Uid);
                Assert.Equal(due, stored.StartTime);
                Assert.Equal("tenant-alpha", stored.TenantTag);
                Assert.Equal(CustomProbeJob.JobKey, stored.JobKey);
                Assert.Equal(returned.Name, stored.Name);
                Assert.Equal(returned.CanonicalName, stored.CanonicalName);
                Assert.False(string.IsNullOrWhiteSpace(stored.Name));
                Assert.Equal("jobs/custom-nested", stored.Job);
                Assert.Equal("orders/42", stored.Subject);
                Assert.Equal("export", stored.Method);
                Assert.Equal("""{"order":42}""", stored.ArgsJson);
                Assert.Equal(ExecutionState.Pending, stored.State);
                Assert.Equal("lower", stored.Variables!["key"]);
                Assert.Equal("upper", stored.Variables["Key"]);
            }

            await scheduler.StopAsync(CancellationToken.None);
        } finally {
            await root.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (File.Exists(schedulingDbPath)) File.Delete(schedulingDbPath);
            if (File.Exists(businessDbPath)) File.Delete(businessDbPath);
        }
    }

    private sealed class StrictOutboundDispatcher : IRequestDispatcher
    {
        public int Calls { get; private set; }

        public Task<TResponse> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
            where TRequest : IRequest<TResponse> {
            Calls++;
            throw new InvalidOperationException($"Unexpected public dispatch for '{typeof(TRequest).Name}'.");
        }
    }

    private sealed class StampTenantTagAdvisor : IRepositoryAddAdvisor<MyExecution>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext             context,
            IRepository<MyExecution>  repository,
            MyExecution               entity,
            MutationOptions           options,
            CancellationToken         ct = default
        ) {
            entity.TenantTag = "tenant-alpha";
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    [System.ComponentModel.DataAnnotations.Schema.Table("BusinessRecords")]
    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    public sealed class BusinessRecord : IIdentifier
    {
        public Guid Uid { get; set; }
        public string? Code { get; set; }
    }

    public sealed class BusinessDbContext(DbContextOptions<BusinessDbContext> options) : DbContext(options)
    {
        public DbSet<BusinessRecord> Records { get; set; } = null!;
    }

    private static async Task<ServiceProvider> BuildEfHostAsync(
        SqliteConnection connection,
        MutableClock     clock,
        CustomProbeJob   probe
    ) {
        var services = new ServiceCollection();
        services.AddDbContextFactory<CustomSchedulingDbContext>(options => options
                     .UseSqlite(connection)
                     .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<MyJob, EfCoreRepository<CustomSchedulingDbContext, MyJob>>();
        services.AddRepository<MyExecution, EfCoreRepository<CustomSchedulingDbContext, MyExecution>>();
        SchedulingTestResources.AddResourceTypeResolver(services, typeof(MyJob), typeof(MyExecution));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<MyJob>, AdviceAddResourceName<MyJob>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<MyExecution>, AdviceAddResourceName<MyExecution>>());
        services.AddScoped<IUnitOfWork<CustomSchedulingDbContext>, EfCoreUnitOfWork<CustomSchedulingDbContext>>();
        services.AddSingleton<TimeProvider>(clock);

        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseScheduling<MyJob, MyExecution>().WithJob<CustomProbeJob>();
        builder.Invoke(services);
        services.AddSchemataSchedulingRepositoryStore<MyJob, MyExecution>();
        services.AddSingleton(probe);

        var root = services.BuildServiceProvider();
        await using (var scope = root.CreateAsyncScope()) {
            await scope.ServiceProvider.GetRequiredService<CustomSchedulingDbContext>().Database.EnsureCreatedAsync();
        }

        return root;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_Custom_Entities_Preserve_WriteBack_While_Occurrence_Recovery_Stays_Local(bool rabbitMqBeforeScheduling) {
        using var broker   = new BrokerPair(serviceName: $"sched-custom-r6-{rabbitMqBeforeScheduling}", autoForward: true);
        var workerDbCs     = $"Data Source=sched-custom-worker-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
        var clientDbCs     = $"Data Source=sched-custom-client-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
        await using var workerKeep = new SqliteConnection(workerDbCs);
        await using var clientKeep = new SqliteConnection(clientDbCs);
        await workerKeep.OpenAsync();
        await clientKeep.OpenAsync();

        var clock = new MutableClock(new(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
        var probe = new CustomProbeJob();

        void ConfigureContainer(IServiceCollection services, bool isWorker) {
            services.AddLogging();
            if (rabbitMqBeforeScheduling) {
                if (isWorker) {
                    broker.ConfigureWorker(services);
                } else {
                    broker.ConfigureClient(services);
                }
            }

            var cs = isWorker ? workerDbCs : clientDbCs;
            services.AddDbContextFactory<CustomSchedulingDbContext>(o => o
                .UseSqlite(cs)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<MyJob, EfCoreRepository<CustomSchedulingDbContext, MyJob>>();
            services.AddRepository<MyExecution, EfCoreRepository<CustomSchedulingDbContext, MyExecution>>();
            SchedulingTestResources.AddResourceTypeResolver(services, typeof(MyJob), typeof(MyExecution));
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<MyJob>, AdviceAddResourceName<MyJob>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<MyExecution>, AdviceAddResourceName<MyExecution>>());
            if (isWorker) {
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<MyExecution>, StampTenantTagAdvisor>());
            } else {
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<MyJob>, ForbidSchedulingClientWriteAdvisor<MyJob>>());
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<MyExecution>, ForbidSchedulingClientWriteAdvisor<MyExecution>>());
            }

            services.AddScoped<IUnitOfWork<CustomSchedulingDbContext>, EfCoreUnitOfWork<CustomSchedulingDbContext>>();
            services.AddSingleton<TimeProvider>(clock);

            var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
            builder.UseScheduling<MyJob, MyExecution>().WithJob<CustomProbeJob>();
            builder.Invoke(services);
            services.AddSchemataSchedulingRepositoryStore<MyJob, MyExecution>();
            services.AddSingleton(probe);

            if (!rabbitMqBeforeScheduling) {
                if (isWorker) {
                    broker.ConfigureWorker(services);
                } else {
                    broker.ConfigureClient(services);
                }
            }
        }

        var clientServices = new ServiceCollection();
        ConfigureContainer(clientServices, isWorker: false);
        var workerServices = new ServiceCollection();
        ConfigureContainer(workerServices, isWorker: true);

        await using var clientRoot = clientServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var workerRoot = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await using (var init = workerRoot.CreateAsyncScope()) {
            await init.ServiceProvider.GetRequiredService<CustomSchedulingDbContext>().Database.EnsureCreatedAsync();
        }

        clientRoot.GetRequiredService<IScheduledJobRegistry>().Register<CustomProbeJob>(CustomProbeJob.JobKey);
        workerRoot.GetRequiredService<IScheduledJobRegistry>().Register<CustomProbeJob>(CustomProbeJob.JobKey);

        var scheduler = workerRoot.GetRequiredService<IScheduler<MyJob, MyExecution>>();
        await broker.RunWorkerAsync(workerRoot, BrokerPair.Timeout, CancellationToken.None, async ct => {
            var clientScheduler = clientRoot.GetRequiredService<IScheduler<MyJob, MyExecution>>();
            var job = new MyJob {
                Name         = "remote-custom-job",
                JobKey       = CustomProbeJob.JobKey,
                ScheduleType = ScheduleType.OneTime,
                State        = JobState.Active,
                NextRunTime  = clock.Now.AddHours(1),
            };
            await clientScheduler.ScheduleAsync(job, ct);
            Assert.False(string.IsNullOrWhiteSpace(job.CanonicalName));
            Assert.NotEqual(Guid.Empty, job.Uid);

            var requestCount = broker.Requests.Count;
            var replyCount = broker.Replies.Count;
            foreach (var root in new[] { clientRoot, workerRoot }) {
                await using var scope = root.CreateAsyncScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
                var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    dispatcher.SendAsync<RescheduleJobRequest<MyJob>, Unit>(new(job), ct));
                Assert.StartsWith($"No request contract registered for '{typeof(RescheduleJobRequest<MyJob>)}'.", rejected.Message);
                Assert.Equal(requestCount, broker.Requests.Count);
                Assert.Equal(replyCount, broker.Replies.Count);
            }

            var ctx = new JobContext { Job = job.CanonicalName };
            var triggered = Assert.IsType<MyExecution>(await clientScheduler.TriggerAsync<CustomProbeJob>(ctx, ct));
            Assert.Equal("tenant-alpha", triggered.TenantTag);
            Assert.Same(triggered, ctx.Execution);
            Assert.Equal(triggered.Uid, ctx.ExecutionUid);
            var requests = broker.Requests;
            Assert.Equal(["schemata.scheduling.schedule.v1", "schemata.scheduling.trigger.v1"],
                requests.Select(request => request.RoutingKey));
            foreach (var request in requests) {
                Assert.Equal(request.DeliveryTag, await broker.WaitForAckAsync(request.DeliveryTag, BrokerPair.Timeout, ct));
            }

            // Occurrence recovery runs locally on the worker with ZERO RPCs and preserves pending occurrence identity.
            Guid pendingUid;
            await using (var s = workerRoot.CreateAsyncScope()) {
                var execs = s.ServiceProvider.GetRequiredService<IRepository<MyExecution>>();
                pendingUid = (await execs.SingleOrDefaultAsync(q => q.Where(e => e.Job == job.CanonicalName && e.Uid != triggered.Uid), ct))!.Uid;
            }

            var workerScheduler = workerRoot.GetRequiredService<IScheduler<MyJob, MyExecution>>();
            MyJob persistedJob;
            await using (var s = workerRoot.CreateAsyncScope()) {
                persistedJob = (await s.ServiceProvider.GetRequiredService<IRepository<MyJob>>()
                    .FirstOrDefaultAsync(q => q.Where(j => j.Name == "remote-custom-job"), ct))!;
            }

            var recoveryReplyCount = broker.Replies.Count;
            await workerScheduler.RescheduleAsync(persistedJob, ct);
            Assert.Equal(requests.Count, broker.Requests.Count);
            Assert.Equal(recoveryReplyCount, broker.Replies.Count);

            await using (var s = workerRoot.CreateAsyncScope()) {
                var execs = s.ServiceProvider.GetRequiredService<IRepository<MyExecution>>();
                var recovered = await execs.SingleOrDefaultAsync(q => q.Where(e => e.Uid == pendingUid), ct);
                Assert.NotNull(recovered);
                Assert.Equal(ExecutionState.Pending, recovered.State);
            }

            await clientScheduler.UnscheduleAsync(Assert.IsType<string>(job.CanonicalName), ct);
            var unschedule = Assert.Single(broker.Requests.Skip(2));
            Assert.Equal("schemata.scheduling.unschedule.v1", unschedule.RoutingKey);
            Assert.Equal(unschedule.DeliveryTag, await broker.WaitForAckAsync(unschedule.DeliveryTag, BrokerPair.Timeout, ct));
            await using var read = workerRoot.CreateAsyncScope();
            var jobs = read.ServiceProvider.GetRequiredService<IRepository<MyJob>>();
            var paused = await jobs.SingleOrDefaultAsync(q => q.Where(row => row.Uid == job.Uid), ct);
            Assert.Equal(JobState.Paused, paused?.State);
            var executions = read.ServiceProvider.GetRequiredService<IRepository<MyExecution>>();
            var retired = await executions.SingleOrDefaultAsync(q => q.Where(row => row.Uid == pendingUid), ct);
            Assert.Equal(ExecutionState.Cancelled, retired?.State);
        }, prerequisite: (scheduler.StartAsync, scheduler.StopAsync));
    }
}
