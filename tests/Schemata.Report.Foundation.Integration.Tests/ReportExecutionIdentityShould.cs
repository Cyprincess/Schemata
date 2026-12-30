using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Insight.Foundation.Drivers;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;
using Schemata.Report.Foundation;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Testing;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Advisors;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Models;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Report.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class ReportExecutionIdentityShould
{
    [Theory]
    [InlineData("users/one", true)]
    [InlineData("users/one", false)]
    [InlineData(null, true)]
    public async Task Replay_Durable_Context_Revalidates_Identity_Before_Publishing(string? subject, bool active) {
        var path = Path.Combine(Path.GetTempPath(), $"report-execution-{Guid.NewGuid():n}.db");
        var uid = Guid.NewGuid();
        var clock = new FixedClock();
        try {
            await using (var provider = CreateProvider(path, clock)) {
                await using var scope = provider.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
                await db.Database.EnsureCreatedAsync();
                db.SourceRecords.AddRange(new SourceRecord { Uid = Guid.NewGuid(), Name = "users/one", Value = 1 },
                    new SourceRecord { Uid = Guid.NewGuid(), Name = "two", Value = 2 });
                scope.ServiceProvider.GetRequiredService<ExecutionIdentity>().Subject = subject;
                var captured = MessageContexts.Capture(scope.ServiceProvider);
                db.JobExecutions.Add(new SchemataJobExecution {
                    Uid = uid, Name = "restart", CanonicalName = "operations/restart",
                    JobKey = "schemata.report.generate", State = ExecutionState.Running,
                    ArgsJson = JsonSerializer.Serialize(new ReportRequest {
                        Name = "identity-report", Persist = true,
                    }, SchemataJson.Default),
                    MessageContext = new(captured.Items),
                    StartTime = clock.GetUtcNow().UtcDateTime.AddMinutes(-2),
                    LeaseExpireTime = clock.GetUtcNow().UtcDateTime.AddMinutes(-1),
                    Attempt = 1,
                });
                await db.SaveChangesAsync();
            }

            await using var restarted = CreateProvider(path, clock);
            await using var read = restarted.CreateAsyncScope();
            var database = read.ServiceProvider.GetRequiredService<TestDbContext>();
            if (!active) {
                var identity = await database.SourceRecords.SingleAsync(row => row.Name == "users/one");
                database.SourceRecords.Remove(identity);
                await database.SaveChangesAsync();
            }
            await restarted.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>().DispatchPendingAsync(default);
            var execution = await database.JobExecutions.AsNoTracking().SingleAsync(row => row.Uid == uid);
            Assert.Equal(2, execution.Attempt);
            Assert.NotNull(execution.EndTime);
            Assert.Null(execution.LeaseExpireTime);
            Assert.Null(execution.SettlementState);
            var failure = restarted.GetRequiredService<ReportFailureObserver>().Failure;
            if (subject is null || !active) {
                Assert.Equal(ExecutionState.Failed, execution.State);
                var denial = Assert.IsType<ExecutionIdentityDeniedException>(failure);
                Assert.Equal(subject, denial.Subject);
                Assert.Equal(denial.Message, execution.RecentError);
                Assert.Null(execution.Output);
                Assert.Empty(await database.ReportSnapshots.AsNoTracking().ToListAsync());
                Assert.Empty(await database.ReportSnapshotChunks.AsNoTracking().ToListAsync());
            } else {
                Assert.Null(failure);
                Assert.Equal(ExecutionState.Succeeded, execution.State);
                var output = JsonSerializer.Deserialize<ReportOperationOutput>(execution.Output!, SchemataJson.Default)!;
                Assert.NotNull(output.Snapshot);
                var rows = new List<int>();
                await foreach (var row in read.ServiceProvider.GetRequiredService<IReportSnapshotStore>().ReadRowsAsync(output.Snapshot!)) {
                    rows.Add(Assert.IsType<JsonElement>(row["value"]).GetInt32());
                }
                Assert.Equal(new[] { 1 }, rows);
            }
        } finally {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(ReportDispatchMode.Default)]
    [InlineData(ReportDispatchMode.RabbitMqAfter)]
    public async Task Generate_Preserves_Execution_Identity_And_Operation_Across_Hosts(ReportDispatchMode dispatchMode) {
        var factory = new WebAppFactory(
            dispatchMode,
            clientConfigure: services => {
                services.AddScoped<ExecutionIdentity>();
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IMessageContextPropagator, IdentityPropagator>());
            },
            workerConfigure: services => {
                services.AddScoped<ExecutionIdentity>();
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IMessageContextPropagator, IdentityPropagator>());
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IReportGenerateAdvisor, ResolveIdentity>());
                services.AddScoped<IEntitlementProvider<SourceRecord, QueryInsightRequest>, IdentityEntitlement>();
                services.Configure<SchemataReportOptions>(options => {
                    options.Definitions.Add(new() {
                        Name = "remote-identity-report",
                        Query = new() {
                            Sources    = [new() { Alias = "record", Name = "source-records" }],
                            Selections = [new() { Field = "value" }],
                        },
                    });
                });
            });
        await factory.RunAsync(async unusedToken => {

            using (var seedScope = factory.ExecutionServices.CreateScope()) {
                var db = seedScope.ServiceProvider.GetRequiredService<TestDbContext>();
                db.SourceRecords.Add(new SourceRecord { Uid = Guid.NewGuid(), Name = "users/one", Value = 1 });
                await db.SaveChangesAsync();
            }

            Operation operation;
            await using (var callScope = factory.Services.CreateAsyncScope()) {
                callScope.ServiceProvider.GetRequiredService<ExecutionIdentity>().Subject = "users/one";
                var reports = callScope.ServiceProvider.GetRequiredService<IReportService>();
                operation = await reports.GenerateAsync(new ReportRequest {
                    Name    = "remote-identity-report",
                    Persist = true,
                });
            }

            Assert.NotNull(operation);
            var opName = operation.Name ?? operation.CanonicalName;
            Assert.False(string.IsNullOrWhiteSpace(opName));

            // Verify the execution row on the worker captured the propagated execution identity.
            var opLeaf = opName!.Split('/')[^1];
            using (var verifyScope = factory.ExecutionServices.CreateScope()) {
                var db = verifyScope.ServiceProvider.GetRequiredService<TestDbContext>();
                var execution = await db.JobExecutions.AsNoTracking()
                                        .SingleOrDefaultAsync(row => row.CanonicalName == opName || row.Name == opLeaf);
                Assert.NotNull(execution);
                Assert.NotNull(execution.MessageContext);
                Assert.Equal("users/one", execution.MessageContext["application:report-subject"]);
            }

            if (factory.IsRemote) {
                Assert.NotEmpty(factory.Broker!.Requests);
            }
        });
    }

    private static ServiceProvider CreateProvider(string path, TimeProvider clock) {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clock);
        services.AddDbContextFactory<TestDbContext>(options => options.UseSqlite($"Data Source={path};Pooling=False")
            .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<SourceRecord, EfCoreRepository<TestDbContext, SourceRecord>>();
        services.AddRepository<SchemataReport, EfCoreRepository<TestDbContext, SchemataReport>>();
        services.AddRepository<SchemataReportSnapshot, EfCoreRepository<TestDbContext, SchemataReportSnapshot>>();
        services.AddRepository<SchemataReportSnapshotChunk, EfCoreRepository<TestDbContext, SchemataReportSnapshotChunk>>();
        services.AddRepository<SchemataJob, EfCoreRepository<TestDbContext, SchemataJob>>();
        services.AddRepository<SchemataJobExecution, EfCoreRepository<TestDbContext, SchemataJobExecution>>();
        ReportTestResources.AddResourceTypeResolver(services, typeof(SchemataJob), typeof(SchemataJobExecution));
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReportSnapshot>, AdviceAddResourceName<SchemataReportSnapshot>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReportSnapshotChunk>, AdviceAddResourceName<SchemataReportSnapshotChunk>>());
        services.AddSchemataScheduling();
        services.AddSchemataSchedulingRepositoryStore();
        services.AddScoped<ExecutionIdentity>();
        services.AddSingleton<ReportFailureObserver>();
        services.AddSingleton<IJobLifecycleObserver>(sp => sp.GetRequiredService<ReportFailureObserver>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IMessageContextPropagator, IdentityPropagator>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IReportGenerateAdvisor, ResolveIdentity>());
        services.AddScoped<IEntitlementProvider<SourceRecord, QueryInsightRequest>, IdentityEntitlement>();
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseInsight(insight => {
            insight.AddRepositorySource<SourceRecord, SourceQuery>("source-records", row => new SourceQuery { Value = row.Value, Secret = row.Value });
            insight.AddSourceDriver<RepositoryDriver>(RepositoryDriver.DriverName);
        });
        builder.UseReport().Define("identity-report", definition => definition.From("source-records", "record"));
        builder.Invoke(services);
        var provider = services.BuildServiceProvider();
        var jobs = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<SchemataSchedulingOptions>>().Value.Jobs;
        provider.GetRequiredService<IScheduledJobRegistry>().RegisterAll(jobs.Select(job => job.JobType));
        return provider;
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    private sealed class ExecutionIdentity { public string? Subject { get; set; } }

    private sealed class IdentityPropagator : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) =>
            items["application:report-subject"] = source.GetRequiredService<ExecutionIdentity>().Subject;

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            items.TryGetValue("application:report-subject", out var subject);
            target.GetRequiredService<ExecutionIdentity>().Subject = subject;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ResolveIdentity(ExecutionIdentity identity, TestDbContext database) : IReportGenerateAdvisor
    {
        public int Order => 0;
        public async Task<AdviseResult> AdviseAsync(AdviceContext context, ReportGenerateContext generation, CancellationToken ct) {
            Assert.Null(generation.Principal);
            var user = identity.Subject is null ? null
                : await database.SourceRecords.AsNoTracking().SingleOrDefaultAsync(row => row.Name == identity.Subject, ct);
            if (user is null) throw new ExecutionIdentityDeniedException(identity.Subject);
            generation.Principal = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, user.Name!)], "application"));
            return AdviseResult.Continue;
        }
    }

    private sealed class ExecutionIdentityDeniedException(string? subject) : PermissionDeniedException
    {
        public string? Subject { get; } = subject;
    }

    private sealed class ReportFailureObserver : IJobLifecycleObserver
    {
        public Exception? Failure { get; private set; }

        public Task OnScheduledAsync(SchemataJob job, CancellationToken ct) => Task.CompletedTask;
        public Task OnUnscheduledAsync(SchemataJob job, CancellationToken ct) => Task.CompletedTask;
        public Task OnTriggeredAsync(SchemataJob job, JobContext context, CancellationToken ct) => Task.CompletedTask;
        public Task OnSucceededAsync(SchemataJob job, JobContext context, CancellationToken ct) => Task.CompletedTask;
        public Task OnFailedAsync(SchemataJob job, JobContext context, Exception exception, CancellationToken ct) {
            Failure = exception;
            return Task.CompletedTask;
        }
    }

    private sealed class IdentityEntitlement : IEntitlementProvider<SourceRecord, QueryInsightRequest>
    {
        public Task<Expression<Func<SourceRecord, bool>>?> GenerateEntitlementExpressionAsync(
            AccessContext<QueryInsightRequest> context, ClaimsPrincipal? principal, CancellationToken ct = default) {
            var allowed = principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value == "users/one";
            Expression<Func<SourceRecord, bool>> filter = row => allowed && row.Value == 1;
            return Task.FromResult<Expression<Func<SourceRecord, bool>>?>(filter);
        }
    }
}
