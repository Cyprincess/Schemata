using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Insight.Foundation;
using Schemata.Insight.Skeleton.Drivers;
using Schemata.Insight.Skeleton.Models;
using Schemata.Report.Foundation;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Handlers;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Foundation.Queries;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Advisors;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Models;
using Schemata.Resource.Foundation;
using Schemata.Resource.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Advisors;
using Schemata.Tests.Shared;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Tests.Shared.DomainRequestFixture;

namespace Schemata.Report.Foundation.Integration.Tests;

public sealed class ReportRequestContractsShould
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(0, true)]
    public async Task Report_Preserves_Identity_Precision_Ownership_Veto_And_Single_Rpc_Generate(int mounts, bool mountInspection) {
        using var broker = new BrokerPair(serviceName: "report-domain", autoForward: true);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var setupToken   = guard.Token;
        var vetoSnapshot = false;
        var operations = new InlineTestOperationService();
        var runs = new List<string?>();
        var clock = new ControllableTime(BaseTime);

        using var workerDb = new SqliteConnection("Data Source=:memory:");
        using var clientDb = new SqliteConnection("Data Source=:memory:");
        await workerDb.OpenAsync(setupToken);
        await clientDb.OpenAsync(setupToken);

        void ConfigureReport(IServiceCollection services, bool isWorker) {
            services.AddLogging();
            services.AddSingleton<TimeProvider>(clock);
            services.AddDbContextFactory<ReportDomainDbContext>(o => o
                .UseSqlite(isWorker ? workerDb : clientDb)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<SchemataReport, EfCoreRepository<ReportDomainDbContext, SchemataReport>>();
            services.AddRepository<SchemataReportSnapshot, EfCoreRepository<ReportDomainDbContext, SchemataReportSnapshot>>();
            services.AddRepository<SchemataReportSnapshotChunk, EfCoreRepository<ReportDomainDbContext, SchemataReportSnapshotChunk>>();
            services.AddScoped<IUnitOfWork<ReportDomainDbContext>, EfCoreUnitOfWork<ReportDomainDbContext>>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReport>, AutoNameAdvisor<SchemataReport>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReport>, AdviceAddCanonicalName<SchemataReport>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReportSnapshot>, AutoNameAdvisor<SchemataReportSnapshot>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReportSnapshot>, AdviceAddCanonicalName<SchemataReportSnapshot>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReportSnapshotChunk>, AutoNameAdvisor<SchemataReportSnapshotChunk>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataReportSnapshotChunk>, AdviceAddCanonicalName<SchemataReportSnapshotChunk>>());

            var schemata = new SchemataOptions();
            services.Configure<SchemataInsightOptions>(o => o.Sources["metrics"] = new("probe", new Dictionary<string, object?>()));
            services.AddKeyedSingleton<ISourceDriver>("probe", new PrecisionSourceDriver());
            services.AddSchemataInsight();
            if (!isWorker) {
                services.AddSchemataReport<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(schemata);
            }
            services.Configure<SchemataReportOptions>(o => {
                o.Definitions.Add(new() {
                    Name  = "alpha",
                    Query = new() { Sources = [new() { Alias = "m", Name = "metrics" }] },
                });
                o.Definitions.Add(new() {
                    Name  = "beta",
                    Query = new() { Sources = [new() { Alias = "m", Name = "metrics" }] },
                });
            });

            // Mount snapshot :read through Resource so Resource registers resource.v1.reports/{report}/snapshots.method.read.
            var registry = ResourceRegistry.GetOrAdd(schemata, services);
            registry.Add(
                new ResourceAttribute(typeof(SchemataReportSnapshot), typeof(SchemataReportSnapshot), typeof(SchemataReportSnapshot), typeof(SchemataReportSnapshot)) {
                    Operations = [Operations.Get, Operations.List],
                },
                [new ResourceMethodAttribute(Verbs.Read, typeof(ReadSnapshotHandler<SchemataReportSnapshot>)) { Method = ResourceHttpMethod.Get }]);
            if (mounts > 0) {
                var methods = new List<ResourceMethodAttribute> {
                    new(Verbs.Generate, typeof(GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>), ResourceMethodScope.Collection),
                };
                if (mounts == 2) {
                    methods.Add(new("regenerate", typeof(RegenerateReportHandler), ResourceMethodScope.Collection));
                }

                registry.Add(new ResourceAttribute(typeof(SchemataReport)) { Operations = [] }, methods);
                registry.ActivateAuthorization(typeof(SchemataReport));
                services.AddKeyedSingleton<IResourceTargetPolicy, ReportTargetPolicy>(typeof(SchemataReport));
                var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
                builder.UseSecurity(options => options.PermissionClaimType = ClaimTypes.Role);
                builder.Invoke(services);
            }
            if (mountInspection) {
                registry.Add(new ResourceAttribute(typeof(SchemataReport)) { Operations = [] },
                    [new("inspect", typeof(InspectReportHandler), ResourceMethodScope.Collection)]);
            }
            services.AddSchemataResources(schemata);

            if (isWorker) {
                services.AddSchemataReport<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(schemata);
                services.AddSingleton<IReportGenerateAdvisor>(new ObserveReportRunAdvisor(runs));
                services.AddScoped<IRepositoryAddAdvisor<SchemataReportSnapshot>>(_ =>
                    new ToggleVetoAdvisor<SchemataReportSnapshot>(() => vetoSnapshot));
                // The fixture observes submission before the execution dispatcher can claim the row.
                services.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
                services.AddSchemataSchedulingRepositoryStore();
                services.AddScheduledJob<ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();
                services.AddRepository<SchemataJob, EfCoreRepository<ReportDomainDbContext, SchemataJob>>();
                services.AddRepository<SchemataJobExecution, EfCoreRepository<ReportDomainDbContext, SchemataJobExecution>>();
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, AutoNameAdvisor<SchemataJobExecution>>());
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataJobExecution>, AdviceAddCanonicalName<SchemataJobExecution>>());
                services.AddSingleton<IOperationService>(operations);
                broker.ConfigureWorker(services);
            } else {
                broker.ConfigureClient(services);
            }
        }

        var clientServices = new ServiceCollection();
        ConfigureReport(clientServices, isWorker: false);
        var workerServices = new ServiceCollection();
        ConfigureReport(workerServices, isWorker: true);

        await using var clientRoot = clientServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var workerRoot = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using (var init = workerRoot.CreateAsyncScope()) {
            await init.ServiceProvider.GetRequiredService<ReportDomainDbContext>().Database.EnsureCreatedAsync(setupToken);
        }

        var scheduler = workerRoot.GetRequiredService<IScheduler>();
        await broker.RunDomainWorkerAsync(workerRoot, setupToken, async ct => {
            var alice = Caller("alice", "schemata-report.generate");
            var contracts = workerRoot.GetRequiredService<RequestContracts>();
            await using var callerScope = clientRoot.CreateAsyncScope();
            await using var workerScope = workerRoot.CreateAsyncScope();
            var sampleReq = new ResourceMethodRequest<SchemataReport, RunReportRequest, ReportResult>(
                Verbs.Run, "alpha", new(new ReportRequest { Name = "alpha" }, alice), alice);
            var contract = contracts.Require(sampleReq.GetType(), typeof(ReportResult));
            var encoded  = contract.EncodeRequest(sampleReq, callerScope.ServiceProvider);
            var decoded  = Assert.IsType<ResourceMethodRequest<SchemataReport, RunReportRequest, ReportResult>>(
                contract.DecodeRequest(encoded, alice, workerScope.ServiceProvider));
            Assert.Same(alice, decoded.Principal);
            Assert.Same(alice, decoded.Request.Principal);
            Assert.Equal(sampleReq.Verb, decoded.Verb);
            Assert.Null(decoded.Dispatch);
            Assert.Null(decoded.Request.Operation);
            Assert.Null(decoded.Request.IsCancelled);

            // Bare inner RunReportRequest is NOT registered as a public contract.
            Assert.Throws<InvalidOperationException>(() => contracts.Require(typeof(RunReportRequest), typeof(ReportResult)));

            // 1. Inline report preserves exact numeric precision (Int64 > 2^53, UInt64, Decimal) without JsonElement leaks.
            var reportService = callerScope.ServiceProvider.GetRequiredService<IReportService>();
            var inline = await reportService.RunAsync(new ReportRequest { Name = "alpha", Persist = false }, alice, ct);
            var row = Assert.Single(inline.Response.Rows);
            Assert.Equal(9007199254740993L, Assert.IsType<long>(row["big_int"]));
            Assert.Equal(18446744073709551615UL, Assert.IsType<ulong>(row["big_uint"]));
            Assert.Equal(12345678901234567890.12345678m, Assert.IsType<decimal>(row["exact_dec"]));
            Assert.Equal("upper", row["MixedKey"]);
            Assert.Null(row["mixed_key"]);
            Assert.DoesNotContain(row.Values, v => v is JsonElement);

            // 2. Anonymous persistence rejected by worker advisor.
            await Assert.ThrowsAsync<UnauthenticatedException>(() =>
                reportService.RunAsync(new ReportRequest { Name = "alpha", Persist = true }, null, ct).AsTask());

            // 3. Vetoed snapshot write fails explicitly (never returns success).
            vetoSnapshot = true;
            await Assert.ThrowsAsync<FailedPreconditionException>(() =>
                reportService.RunAsync(new ReportRequest { Name = "alpha", Persist = true }, alice, ct).AsTask());
            vetoSnapshot = false;

            // 4. Persisted snapshot under reports/alpha cannot be read under reports/beta with the same leaf name.
            var persisted = await reportService.RunAsync(new ReportRequest { Name = "alpha", Persist = true }, alice, ct);
            Assert.NotNull(persisted.Snapshot);
            var leaf = persisted.Snapshot!.Split('/')[^1];
            var dispatcher = callerScope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

            var validRead = await dispatcher.SendAsync<ResourceMethodRequest<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotResponse>, ReadSnapshotResponse>(
                new(Verbs.Read, persisted.Snapshot, new ReadSnapshotRequest { CanonicalName = persisted.Snapshot }, alice), ct);
            Assert.Single(validRead.Rows);

            var wrongReportSnapshot = $"reports/beta/snapshots/{leaf}";
            await Assert.ThrowsAsync<NotFoundException>(() =>
                dispatcher.SendAsync<ResourceMethodRequest<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotResponse>, ReadSnapshotResponse>(
                    new(Verbs.Read, wrongReportSnapshot, new ReadSnapshotRequest { CanonicalName = wrongReportSnapshot }, alice), ct));

            // 5. Sync Generate runs inner RunReportRequest locally ONCE with NO second RPC.
            foreach (var output in new string?[] { "plain text", "null", null, "\"quoted\"", " \n{ \"k\": 1 }\t" }) {
                operations.Output = output;
                var reqsBeforeGen = broker.Requests.Count;
                var runsBeforeGen = runs.Count;
                var op = await dispatcher.SendAsync<ResourceMethodRequest<SchemataReport, GenerateReportRequest, Operation>, Operation>(
                    new(Verbs.Generate, "alpha", new GenerateReportRequest { Name = "alpha", Sync = true }, alice), ct);
                Assert.True(op.Done);
                Assert.Equal(output, Assert.IsType<OperationResponse>(op.Response).Output);
                Assert.Equal(reqsBeforeGen + 1, broker.Requests.Count);
                Assert.Equal("alpha", Assert.Single(runs.Skip(runsBeforeGen)));
            }

            if (mounts == 2) {
                var before = broker.Requests.Count;
                await Assert.ThrowsAsync<PermissionDeniedException>(() =>
                    dispatcher.SendAsync<ResourceMethodRequest<SchemataReport, GenerateReportRequest, Operation>, Operation>(
                        new("regenerate", null, new() { Name = "alpha", Sync = true }, alice), ct));
                var regenerated = await dispatcher.SendAsync<ResourceMethodRequest<SchemataReport, GenerateReportRequest, Operation>, Operation>(
                    new("regenerate", null, new() { Name = "alpha", Sync = true }, Caller("bob", "schemata-report.regenerate")), ct);
                Assert.Equal("bob", regenerated.Response?.Output);
                Assert.Equal(before + 2, broker.Requests.Count);
            }

            if (mountInspection) {
                var before = broker.Requests.Count;
                var inspected = await dispatcher.SendAsync<ResourceMethodRequest<SchemataReport, InspectReportRequest, Operation>, Operation>(
                    new("inspect", null, new() { QueryName = "alpha" }, alice), ct);
                Assert.Equal("worker:alpha", inspected.Response?.Output);
                Assert.Equal(before + 1, broker.Requests.Count);

                var mount = workerScope.ServiceProvider.GetRequiredService<ResourceRegistry>();
                Assert.False(mount.TryResolveMethod(typeof(SchemataReport), typeof(IRequestHandler<GenerateReportRequest, Operation>), "inspect", out _));
            }

            var beforeGenerate = broker.Requests.Count;
            var scheduled = await reportService.GenerateAsync(new ReportRequest { Name = "alpha", Persist = true }, ct);
            Assert.False(scheduled.Done);
            var database = workerScope.ServiceProvider.GetRequiredService<ReportDomainDbContext>();
            var execution = await database.Executions.SingleAsync(row => row.CanonicalName == scheduled.CanonicalName, ct);
            Assert.Equal(Verbs.Generate, execution.Method);
            Assert.Equal(ExecutionState.Pending, execution.State);
            Assert.Equal(beforeGenerate + 1, broker.Requests.Count);
        }, workerRoot.GetServices<IHostedService>(), (scheduler.StartAsync, scheduler.StopAsync));
    }

    private sealed class ReportTargetPolicy : IResourceTargetPolicy
    {
        public Task<AccessDecision> EvaluateAsync(ResourceTarget target, ClaimsPrincipal? principal, CancellationToken ct = default) =>
            Task.FromResult(principal?.IsInRole($"schemata-report.{target.Operation}") == true
                              || (principal is null && target.Operation == Verbs.Generate)
                ? AccessDecision.Allowed
                : AccessDecision.Denied);
    }

    private sealed class InspectReportRequest : ICommand<Operation>, IRequestPrincipal
    {
        public string? QueryName { get; set; }
        public ClaimsPrincipal? Principal { get; set; }
    }

    private sealed class InspectReportHandler :
        IRequestHandler<InspectReportRequest, Operation>,
        IRequestHandler<GenerateReportRequest, Operation>
    {
        public Task<Operation> HandleAsync(InspectReportRequest request, AdviceContext context, CancellationToken ct = default) =>
            Task.FromResult(new Operation { Done = true, Response = new() { Output = $"worker:{request.QueryName}" } });

        public Task<Operation> HandleAsync(GenerateReportRequest request, AdviceContext context, CancellationToken ct = default) =>
            throw new InvalidOperationException("The mounted inspection must not handle report generation.");
    }

    private sealed class RegenerateReportHandler : IRequestHandler<GenerateReportRequest, Operation>
    {
        public Task<Operation> HandleAsync(GenerateReportRequest request, AdviceContext context, CancellationToken ct = default) =>
            Task.FromResult(new Operation { Done = true, Response = new() { Output = request.Principal?.Identity?.Name } });
    }

    private sealed class ReportDomainDbContext(DbContextOptions<ReportDomainDbContext> options) : DbContext(options)
    {
        public DbSet<SchemataReport>              Reports   => Set<SchemataReport>();
        public DbSet<SchemataReportSnapshot>      Snapshots => Set<SchemataReportSnapshot>();
        public DbSet<SchemataReportSnapshotChunk> Chunks    => Set<SchemataReportSnapshotChunk>();
        public DbSet<SchemataJob> Jobs => Set<SchemataJob>();
        public DbSet<SchemataJobExecution> Executions => Set<SchemataJobExecution>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) {
            modelBuilder.Entity<SchemataReport>().OwnsOne(r => r.Retention);
        }
    }

    private sealed class ObserveReportRunAdvisor(List<string?> runs) : IReportGenerateAdvisor
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, ReportGenerateContext generation, CancellationToken ct = default) {
            if (generation.Request.Persist && generation.Principal is null) {
                throw new UnauthenticatedException();
            }

            runs.Add(generation.Report);
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class InlineTestOperationService : IOperationService
    {
        public string? Output { get; set; }

        public ValueTask<Operation> GetAsync(string operation, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask<Operation> WaitAsync(string operation, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask<Operation> WaitAsync(string operation, AdviceContext parent, CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask<Operation> CancelAsync(string operation, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public ValueTask<Operation> CancelAsync(string operation, AdviceContext parent, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public async ValueTask<Operation> ExecuteAsync(
            string                                                method,
            Func<Operation, CancellationToken, ValueTask<string?>> execute,
            CancellationToken                                     ct = default
        ) {
            var op = new Operation {
                Name          = "op-sync-1",
                CanonicalName = "operations/op-sync-1",
                Metadata      = new OperationMetadata { Method = method, StartTime = BaseTime.UtcDateTime },
            };
            await execute(op, ct);
            op.Done     = true;
            op.Response = new OperationResponse { Output = Output };
            return op;
        }
    }
}
