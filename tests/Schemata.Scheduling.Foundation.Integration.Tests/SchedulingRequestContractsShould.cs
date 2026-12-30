using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Resource.Skeleton;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Tests.Shared;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Tests.Shared.DomainRequestFixture;
using PrimaryKeyAttribute = Schemata.Abstractions.Entities.PrimaryKeyAttribute;
using ValidationException = Schemata.Abstractions.Exceptions.ValidationException;

namespace Schemata.Scheduling.Foundation.Integration.Tests;

public sealed class SchedulingRequestContractsShould
{
    [Fact]
    public async Task Scheduling_RoundTrips_Custom_Entities_WriteBack_And_Rejects_Unknown_JobKey() {
        using var broker = new BrokerPair(serviceName: "sched-domain", autoForward: true);
        var setupToken   = CancellationToken.None;

        var clock = new ControllableTime(BaseTime);
        JsonElement? malformedReply = null;
        var senderRegistry = new DefaultScheduledJobRegistry();
        senderRegistry.Register<NoOpScheduledJob>("unregistered.job");
        using var workerDb = new SqliteConnection($"Data Source=scheduling-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
        using var clientDb = new SqliteConnection($"Data Source=scheduling-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
        await workerDb.OpenAsync(setupToken);
        await clientDb.OpenAsync(setupToken);

        void ConfigureScheduling(IServiceCollection services, bool isWorker) {
            services.AddLogging();
            services.AddSingleton<TimeProvider>(clock);
            services.AddDbContextFactory<SchedulingDomainDbContext>(o => o
                .UseSqlite((isWorker ? workerDb : clientDb).ConnectionString)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<CustomSchedJob, EfCoreRepository<SchedulingDomainDbContext, CustomSchedJob>>();
            services.AddRepository<CustomSchedExecution, EfCoreRepository<SchedulingDomainDbContext, CustomSchedExecution>>();
            services.AddScoped<IUnitOfWork<SchedulingDomainDbContext>, EfCoreUnitOfWork<SchedulingDomainDbContext>>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<CustomSchedJob>, AutoNameAdvisor<CustomSchedJob>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<CustomSchedJob>, AdviceAddCanonicalName<CustomSchedJob>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<CustomSchedExecution>, AutoNameAdvisor<CustomSchedExecution>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<CustomSchedExecution>, AdviceAddCanonicalName<CustomSchedExecution>>());
            services.AddSingleton<IResourceTypeResolver>(new FixedResourceTypeResolver(typeof(CustomSchedJob), typeof(CustomSchedExecution)));
            if (isWorker) {
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<CustomSchedExecution>, StampCustomExecAdvisor>());
            }

            services.AddSchemataScheduling<CustomSchedJob, CustomSchedExecution>();
            services.AddSchemataSchedulingRepositoryStore<CustomSchedJob, CustomSchedExecution>();
            if (isWorker) {
                services.AddScheduledJob<NoOpScheduledJob>();
                var codecType = typeof(IRequestCodec<UnscheduleJobRequest, Unit>);
                var implementation = services.Single(d => d.ServiceType == codecType).ImplementationType!;
                services.Replace(ServiceDescriptor.Scoped<IRequestCodec<UnscheduleJobRequest, Unit>>(sp => {
                    var codec = (IRequestCodec<UnscheduleJobRequest, Unit>)ActivatorUtilities.CreateInstance(sp, implementation);
                    var reply = new Mock<IRequestCodec<UnscheduleJobRequest, Unit>>(MockBehavior.Strict);
                    reply.Setup(c => c.EncodeRequest(It.IsAny<UnscheduleJobRequest>()))
                         .Returns((UnscheduleJobRequest request) => codec.EncodeRequest(request));
                    reply.Setup(c => c.DecodeRequest(It.IsAny<JsonElement>(), It.IsAny<ClaimsPrincipal?>()))
                         .Returns((JsonElement body, ClaimsPrincipal? principal) => codec.DecodeRequest(body, principal));
                    reply.Setup(c => c.EncodeResponse(It.IsAny<Unit>()))
                         .Returns((Unit result) => malformedReply ?? codec.EncodeResponse(result));
                    reply.Setup(c => c.DecodeResponse(It.IsAny<JsonElement>()))
                         .Returns((JsonElement body) => codec.DecodeResponse(body));
                    return reply.Object;
                }));
                broker.ConfigureWorker(services);
            } else {
                services.Replace(ServiceDescriptor.Singleton<IScheduledJobRegistry>(senderRegistry));
                broker.ConfigureClient(services);
            }
        }

        var clientServices = new ServiceCollection();
        ConfigureScheduling(clientServices, isWorker: false);
        var workerServices = new ServiceCollection();
        ConfigureScheduling(workerServices, isWorker: true);

        await using var clientRoot = clientServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var workerRoot = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using (var init = workerRoot.CreateAsyncScope()) {
            await init.ServiceProvider.GetRequiredService<SchedulingDomainDbContext>().Database.EnsureCreatedAsync(setupToken);
        }

        var workerScheduler = workerRoot.GetRequiredService<IScheduler<CustomSchedJob, CustomSchedExecution>>();
        await broker.RunDomainWorkerAsync(workerRoot, setupToken, async ct => {
            var contracts = workerRoot.GetRequiredService<RequestContracts>();
            Assert.Throws<InvalidOperationException>(() => contracts.Require(typeof(RescheduleJobRequest<CustomSchedJob>), typeof(Unit)));

            var clientScheduler = clientRoot.GetRequiredService<IScheduler<CustomSchedJob, CustomSchedExecution>>();
            var job = new CustomSchedJob {
                Name         = "nightly",
                JobKey       = NoOpScheduledJob.Key,
                ScheduleType = ScheduleType.OneTime,
                State        = JobState.Active,
                NextRunTime  = BaseTime.UtcDateTime.AddHours(1),
                CustomRegion = "eu-west",
            };
            await clientScheduler.ScheduleAsync(job, new Dictionary<string, string?> { ["MixedKey"] = "Value1" }, ct);
            Assert.False(string.IsNullOrWhiteSpace(job.CanonicalName));
            Assert.NotEqual(Guid.Empty, job.Uid);

            senderRegistry.Register<SenderProbeJob>(NoOpScheduledJob.Key);
            var triggerContext = new JobContext {
                Job       = job.CanonicalName,
                StartTime = BaseTime.UtcDateTime.AddMinutes(5),
                Variables = new Dictionary<string, string?> { ["CaseA"] = "1", ["casea"] = "2" },
            };
            await using var caller = clientRoot.CreateAsyncScope();
            var dispatcher = caller.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var exec = await clientScheduler.TriggerAsync<SenderProbeJob>(triggerContext, ct);
            var customExec = Assert.IsType<CustomSchedExecution>(exec);
            Assert.Equal("exec-worker-tag", customExec.WorkerTag);
            Assert.Equal(BaseTime.UtcDateTime.AddMinutes(5), customExec.StartTime);
            Assert.NotEqual(Guid.Empty, customExec.Uid);
            Assert.Same(customExec, triggerContext.Execution);
            Assert.Equal(customExec.Uid, triggerContext.ExecutionUid);
            Assert.Equal("1", customExec.Variables!["CaseA"]);
            Assert.Equal("2", customExec.Variables["casea"]);

            var beforeRecovery = broker.Requests.Count;
            await using (var read = workerRoot.CreateAsyncScope()) {
                var db = read.ServiceProvider.GetRequiredService<SchedulingDomainDbContext>();
                var occurrence = await db.Executions.AsNoTracking().SingleAsync(row => row.Job == job.CanonicalName && row.Uid != customExec.Uid, ct);
                var persisted = await db.Jobs.AsNoTracking().SingleAsync(row => row.Uid == job.Uid, ct);
                var triggered = await db.Executions.AsNoTracking().SingleAsync(row => row.Uid == customExec.Uid, ct);
                Assert.Equal("eu-west", persisted.CustomRegion);
                Assert.NotNull(persisted.Variables);
                Assert.NotNull(occurrence.Variables);
                Assert.Equal(KeyValuePair.Create<string, string?>("MixedKey", "Value1"), Assert.Single(persisted.Variables));
                Assert.Equal(KeyValuePair.Create<string, string?>("MixedKey", "Value1"), Assert.Single(occurrence.Variables));
                Assert.False(string.IsNullOrWhiteSpace(triggered.CanonicalName));
                Assert.Equal(triggered.CanonicalName, customExec.CanonicalName);
                await workerRoot.GetRequiredService<DefaultScheduler<CustomSchedJob, CustomSchedExecution>>().RescheduleAsync(persisted, ct);
                Assert.Equal(ExecutionState.Pending, (await db.Executions.AsNoTracking().SingleAsync(row => row.Uid == occurrence.Uid, ct)).State);
            }
            Assert.Equal(beforeRecovery, broker.Requests.Count);

            await clientScheduler.UnscheduleAsync(job.CanonicalName!, ct);

            foreach (var json in new[] { """{"unexpected":1}""", "null", "[]" }) {
                job.Name = $"invalid-reply-{broker.Requests.Count}";
                job.CanonicalName = null;
                job.Uid = Guid.Empty;
                await clientScheduler.ScheduleAsync(job, ct);
                malformedReply = JsonSerializer.Deserialize<JsonElement>(json);
                var before = broker.Requests.Count;
                var unknown = await Assert.ThrowsAsync<RequestDispatchException>(() => clientScheduler.UnscheduleAsync(job.CanonicalName!, ct));
                Assert.Equal(DispatchOutcome.Unknown, unknown.Outcome);
                Assert.Equal(before + 1, broker.Requests.Count);
                await using var read = workerRoot.CreateAsyncScope();
                var db = read.ServiceProvider.GetRequiredService<SchedulingDomainDbContext>();
                Assert.Equal(JobState.Paused, (await db.Jobs.SingleAsync(row => row.Uid == job.Uid, ct)).State);
                malformedReply = null;
            }

            await using var workerScope = workerRoot.CreateAsyncScope();
            var database = workerScope.ServiceProvider.GetRequiredService<SchedulingDomainDbContext>();
            var jobCount = await database.Jobs.CountAsync(ct);
            var executionCount = await database.Executions.CountAsync(ct);
            foreach (var key in new[] { "unregistered.job", NoOpScheduledJob.Key.ToUpperInvariant() }) {
                var badJob = new CustomSchedJob { Name = "rejected", JobKey = key, NextRunTime = BaseTime.UtcDateTime.AddHours(1) };
                var before = broker.Requests.Count;
                await Assert.ThrowsAsync<FailedPreconditionException>(() => clientScheduler.ScheduleAsync(badJob, ct));
                var trigger = new TriggerJobRequest<CustomSchedExecution>(key, new(null, null, [], null, BaseTime.UtcDateTime.AddHours(1), null, null));
                if (key == "unregistered.job") {
                    await Assert.ThrowsAsync<FailedPreconditionException>(() =>
                        clientScheduler.TriggerAsync<NoOpScheduledJob>(new() { StartTime = trigger.Input.StartTime }, ct));
                } else {
                    await Assert.ThrowsAsync<FailedPreconditionException>(() =>
                        dispatcher.SendAsync<TriggerJobRequest<CustomSchedExecution>, CustomSchedExecution>(trigger, ct));
                }
                Assert.Equal(before + 2, broker.Requests.Count);
                var local = workerScope.ServiceProvider.GetRequiredService<IRequestExecutor>();
                await Assert.ThrowsAsync<FailedPreconditionException>(() =>
                    local.StartAsync<ScheduleJobRequest<CustomSchedJob>, CustomSchedJob>(new(badJob, null, false), workerScope.ServiceProvider, ct));
                await Assert.ThrowsAsync<FailedPreconditionException>(() =>
                    local.StartAsync<TriggerJobRequest<CustomSchedExecution>, CustomSchedExecution>(trigger, workerScope.ServiceProvider, ct));
                Assert.Equal(before + 2, broker.Requests.Count);
            }
            Assert.Equal(jobCount, await database.Jobs.CountAsync(ct));
            Assert.Equal(executionCount, await database.Executions.CountAsync(ct));
        }, workerRoot.GetServices<IHostedService>(), (workerScheduler.StartAsync, workerScheduler.StopAsync));
    }

    [Table("CustomSchedJobs")]
    [CanonicalName("jobs/{job}")]
    [PrimaryKey(nameof(Uid))]
    public sealed class CustomSchedJob : SchemataJob
    {
        public string? CustomRegion { get; set; }
    }

    [Table("CustomSchedExecutions")]
    [CanonicalName("operations/{operation}")]
    [PrimaryKey(nameof(Uid))]
    public sealed class CustomSchedExecution : SchemataJobExecution
    {
        public string? WorkerTag { get; set; }
    }

    private sealed class StampCustomExecAdvisor : IRepositoryAddAdvisor<CustomSchedExecution>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext                     ctx,
            IRepository<CustomSchedExecution> repo,
            CustomSchedExecution              entity,
            MutationOptions                   options,
            CancellationToken                 ct = default
        ) {
            entity.WorkerTag = "exec-worker-tag";
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    [ScheduledJob(Key)]
    private sealed class NoOpScheduledJob : IScheduledJob
    {
        public const string Key = "domain.noop.v1";

        public static string JobKey => Key;

        public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class SenderProbeJob : IScheduledJob
    {
        public static string JobKey => NoOpScheduledJob.Key;

        public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct = default) =>
            throw new InvalidOperationException("The submitting host must not execute the job.");
    }

    private sealed class FixedResourceTypeResolver(params Type[] types) : IResourceTypeResolver
    {
        public Type? Resolve(string name) =>
            types.FirstOrDefault(t => ResourceNameDescriptor.ForType(t).ParseCanonicalName(name) is not null);

        public Type? ResolveCollection(string collection) =>
            types.FirstOrDefault(t => string.Equals(ResourceNameDescriptor.ForType(t).Collection, collection, StringComparison.Ordinal));
    }

    private sealed class SchedulingDomainDbContext(DbContextOptions<SchedulingDomainDbContext> options) : DbContext(options)
    {
        public DbSet<CustomSchedJob>       Jobs       => Set<CustomSchedJob>();
        public DbSet<CustomSchedExecution> Executions => Set<CustomSchedExecution>();
    }
}
