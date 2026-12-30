using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Actor.Skeleton;
using Schemata.Dispatch.Advisors;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Schemata.Core;
using Schemata.Report.Skeleton;
using Schemata.Abstractions.Entities;
using Schemata.Report.Actor.Tests.Fixtures;
using Schemata.Abstractions.Exceptions;
using Schemata.Report.Foundation.Commands;
using Schemata.Dispatch;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Schemata.Report.Skeleton.Models;
using Schemata.Scheduling.Skeleton;
using Xunit;

namespace Schemata.Report.Actor.Tests;

/// <summary>
///     Concurrency acceptance for the Report.Actor bridge (spec §7.2). With the bridge installed,
///     N tasks fire the real scheduled generation job
///     (<see cref="ReportGenerationJob{TReport,TSnapshot,TChunk}" /> → dispatcher → the wrapped
///     <c>RunReportRequest</c> handler) at the same report name simultaneously, each from its own
///     DI scope; the per-name actor serializes every generation, no concurrency conflict is
///     raised, and retention converges to exactly one succeeded snapshot. The control group
///     parks the first ungated generation mid-write through
///     <see cref="SnapshotFinalizationGate" />, proving a second generation of the same report
///     runs to completion inside that window — the overlap the bridge makes impossible.
/// </summary>
[Trait("Category", "Integration")]
public class ReportActorConcurrencyShould
{
    private const int Concurrency = 16;

    [Fact]
    public async Task Concurrent_Scheduled_Generations_Of_Same_Report_Serialize_Without_Conflict_With_Actor() {
        await using var harness = await ReportActorConcurrencyHarness.BuildAsync(withActor: true);

        var outcome = await RunConcurrentGenerationsAsync(harness);

        Assert.Empty(outcome.Conflicts);
        var succeeded = await SucceededSnapshotsAsync(harness);
        Assert.Single(succeeded);
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(ReportActorConcurrencyHarness.ReportName, null, false)]
    [InlineData("reports/daily", "daily", false)]
    [InlineData("daily", "reports/daily", false)]
    [InlineData("reports/daily", "daily", true)]
    public async Task Synchronous_Generation_Composes_Run_For_The_Same_Report(string name, string? alias, bool reject) {
        var operations = new Mock<IOperationService>();
        operations.Setup(service => service.ExecuteAsync(
                "generate", It.IsAny<Func<Operation, CancellationToken, ValueTask<string?>>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, Func<Operation, CancellationToken, ValueTask<string?>> execute, CancellationToken ct) => {
                var operation = new Operation { Name = "inline", CanonicalName = "operations/inline" };
                await execute(operation, ct);
                operation.Done = true;
                return operation;
            });
        var run = new RunWithAliasAdvisor(alias, reject);
        await using var harness = await ReportActorConcurrencyHarness.BuildAsync(withActor: true, configure: services => {
            services.AddSingleton(operations.Object);
            services.AddSingleton<IRequestPipelineAdvisor<RunReportRequest, ReportResult>>(run);
        });
        await using var scope = harness.Root.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        if (alias is not null) {
            var configured = await scope.ServiceProvider.GetRequiredService<IReportDefinitionStore>()
                .ResolveAsync(ReportActorConcurrencyHarness.ReportName);
            var description = configured!.Value.Report;
            description.Uid = Guid.NewGuid();
            description.Name = "daily";
            description.CanonicalName = "reports/daily";
            db.Add(description);
            await db.SaveChangesAsync();
        }

        var request = new GenerateReportRequest { Name = name, Persist = true, Sync = true };
        var op = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
            .SendAsync<GenerateReportRequest, Operation>(request).WaitAsync(TimeSpan.FromSeconds(10));
        if (reject) {
            await Assert.ThrowsAsync<PermissionDeniedException>(() => op);
            Assert.Empty(await db.Set<SchemataReportSnapshot>().AsNoTracking().ToListAsync());
        } else {
            var result = await op;
            Assert.True(result.Done);
            Assert.Null(result.Error);
            var snapshot = Assert.Single(await db.Set<SchemataReportSnapshot>().AsNoTracking().ToListAsync());
            Assert.Equal(SnapshotState.Succeeded, snapshot.State);
            Assert.Equal(alias is null ? ReportActorConcurrencyHarness.ReportName : "daily", snapshot.Report);
            Assert.Equal(3, snapshot.RowCount);
            Assert.Equal("operations/inline", snapshot.Operation);
        }
        Assert.Equal(1, run.Calls);
        Assert.Equal(name, request.Name);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Accepted_Generation_Completes_Nested_Run_During_Graceful_Shutdown() {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        var operations = new Mock<IOperationService>(MockBehavior.Strict);
        operations.Setup(service => service.ExecuteAsync(
                "generate", It.IsAny<Func<Operation, CancellationToken, ValueTask<string?>>>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, Func<Operation, CancellationToken, ValueTask<string?>> execute, CancellationToken ct) => {
                var operation = new Operation { Name = "drain", CanonicalName = "operations/drain" };
                entered.SetResult();
                await release.Task;
                await execute(operation, ct);
                operation.Done = true;
                return operation;
            });
        await using var harness = await ReportActorConcurrencyHarness.BuildAsync(withActor: true, configure: services =>
            services.AddSingleton(operations.Object));
        await using var scope = harness.Root.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var generation = dispatcher.SendAsync<GenerateReportRequest, Operation>(
            new() { Name = ReportActorConcurrencyHarness.ReportName, Persist = true, Sync = true });
        Task shutdown;
        try {
            await entered.Task.WaitAsync(timeout);
            shutdown = harness.Root.GetRequiredService<IActorSystemLifetime>().BeginShutdown();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                scope.ServiceProvider.GetRequiredService<IActorSystem>().GetAsync(new("report", "new")));
            Assert.False(shutdown.IsCompleted);
        } finally {
            release.TrySetResult();
        }

        var operation = await generation.WaitAsync(timeout);
        await shutdown.WaitAsync(timeout);
        Assert.True(operation.Done);
        Assert.Null(operation.Error);
        var snapshot = Assert.Single(await SucceededSnapshotsAsync(harness));
        Assert.Equal("operations/drain", snapshot.Operation);
        Assert.Equal(3, snapshot.RowCount);
    }

    private sealed class RunWithAliasAdvisor(string? alias, bool reject) : IRequestPipelineAdvisor<RunReportRequest, ReportResult>
    {
        public int Order => 0;
        public int Calls { get; private set; }

        public Task<ReportResult> AdviseAsync(AdviceContext ctx, RunReportRequest request,
            RequestHandlerContinuation<ReportResult> next, CancellationToken ct) {
            Calls++;
            if (alias is not null) request.Request.Name = alias;
            return reject ? Task.FromException<ReportResult>(new PermissionDeniedException()) : next(ct);
        }
    }

    [Trait("Layer", "Component")]
    [Fact]
    public async Task Configured_Report_Uses_Its_Declared_Name_Without_Rewriting_The_Request() {
        await using var harness = await ReportActorConcurrencyHarness.BuildAsync(withActor: true);
        await using var scope = harness.Root.CreateAsyncScope();
        var request = new ReportRequest { Name = ReportActorConcurrencyHarness.ReportName, Persist = true };
        var result = await scope.ServiceProvider.GetRequiredService<IReportService>().RunAsync(request);
        Assert.Equal(ReportActorConcurrencyHarness.ReportName, request.Name);
        var store = scope.ServiceProvider.GetRequiredService<IReportSnapshotStore>();
        var snapshot = await store.GetAsync(result.Snapshot!);
        Assert.NotNull(snapshot);
        Assert.Equal(ReportActorConcurrencyHarness.ReportName, snapshot.Report);
        Assert.Equal(3, snapshot.RowCount);
    }

    [Trait("Layer", "Component")]
    [Fact]
    public async Task Conflicting_Selection_Rejects_Before_Definition_Store_Construction_With_Actor() {
        var services = new ServiceCollection();
        services.AddLogging();
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseReport().UseActor();
        builder.UseReport<ConflictingReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>().UseActor();
        builder.Invoke(services);
        services.AddSingleton<IReportDefinitionStore>(_ => throw new InvalidOperationException("Definition store constructed before selection guard."));
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        await Assert.ThrowsAsync<FailedPreconditionException>(() => dispatcher.SendAsync<RunReportRequest, ReportResult>(
            new(new() { Name = "reports/daily", Persist = true }, null)));
        await Assert.ThrowsAsync<FailedPreconditionException>(() => dispatcher.SendAsync<GenerateReportRequest, Schemata.Abstractions.Resource.Operation>(
            new() { Name = "reports/daily", Persist = true, Sync = true }));
    }

    [CanonicalName("reports/{report}")]
    public sealed class ConflictingReport : SchemataReport;

    [Fact]
    public async Task Inline_Request_Bypasses_The_Actor_And_Still_Runs_With_Bridge_Installed() {
        await using var harness = await ReportActorConcurrencyHarness.BuildAsync(withActor: true);
        await using var scope   = harness.Root.CreateAsyncScope();

        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var request    = new RunReportRequest(
            new() {
                Persist = false,
                Query   = new() { Sources = { new("record", "source-records") } },
            },
            null);

        var result = await dispatcher.SendAsync<RunReportRequest, ReportResult>(request, CancellationToken.None);

        Assert.Equal(3, result.Response.Rows.Count);
    }

    [Fact]
    public async Task Second_Ungated_Generation_Completes_While_The_First_Is_Mid_Write_And_Retention_Converges() {
        var gate = new SnapshotFinalizationGate();
        await using var harness = await ReportActorConcurrencyHarness.BuildAsync(withActor: false, snapshotAdvisor: gate);

        var first = Task.Run(() => ExecuteGenerationAsync(harness));
        Task? second = null;
        List<Exception>? failures = null;
        try {
            // The first generation is parked at finalization: chunks committed, header not yet Succeeded.
            var ready = await Task.WhenAny(gate.Holding, first).WaitAsync(TimeSpan.FromSeconds(30));
            if (ready == first) {
                await first;
                Assert.Fail("The first generation completed before reaching snapshot finalization.");
            }

            second = ExecuteGenerationAsync(harness);
            await second;
            var overlapped = await SucceededSnapshotsAsync(harness);
            var secondUid  = Assert.Single(overlapped).Uid;

            gate.Release();
            await first.WaitAsync(TimeSpan.FromSeconds(30));

            var retained = Assert.Single(await SucceededSnapshotsAsync(harness));
            Assert.NotEqual(secondUid, retained.Uid);
        } catch (Exception error) {
            (failures ??= []).Add(error);
        } finally {
            gate.Release();
            try { await first; }
            catch (Exception error) {
                if (failures?.Contains(error) is not true) (failures ??= []).Add(error);
            }
            if (second is not null) {
                try { await second; }
                catch (Exception error) {
                    if (failures?.Contains(error) is not true) (failures ??= []).Add(error);
                }
            }
        }
        if (failures is { Count: 1 }) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        if (failures is not null) throw new AggregateException(failures);
    }

    private static async Task<ConcurrencyOutcome> RunConcurrentGenerationsAsync(ReportActorConcurrencyHarness harness) {
        using var ready = new Barrier(Concurrency);
        var tasks = Enumerable.Range(0, Concurrency)
                              .Select(_ => Task.Run(async () => {
                                  var job = harness.Root.GetRequiredService<
                                      ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();
                                  var context = new JobContext {
                                      Variables = new Dictionary<string, string?> { ["report"] = ReportActorConcurrencyHarness.ReportName },
                                  };
                                  ready.SignalAndWait();
                                  try {
                                      await job.ExecuteAsync(context, new global::Schemata.Abstractions.Advisors.AdviceContext(new global::Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider()), CancellationToken.None);
                                      return (Exception?)null;
                                  }
                                  catch (AbortedException ex) {
                                      return ex;
                                  }
                              }))
                              .ToArray();
        var results = await Task.WhenAll(tasks);
        return new(results.Where(result => result is not null).ToList()!);
    }

    private static async Task<List<SchemataReportSnapshot>> SucceededSnapshotsAsync(ReportActorConcurrencyHarness harness) {
        await using var scope   = harness.Root.CreateAsyncScope();
        var             factory = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        return await factory.Set<SchemataReportSnapshot>()
                            .Where(snapshot => snapshot.Report == ReportActorConcurrencyHarness.ReportName
                                            && snapshot.State == SnapshotState.Succeeded)
                            .ToListAsync();
    }

    private static async Task ExecuteGenerationAsync(ReportActorConcurrencyHarness harness) {
        var job = harness.Root.GetRequiredService<
            ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();
        var context = new JobContext {
            Variables = new Dictionary<string, string?> { ["report"] = ReportActorConcurrencyHarness.ReportName },
        };
        await job.ExecuteAsync(context, new global::Schemata.Abstractions.Advisors.AdviceContext(new global::Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider()), CancellationToken.None);
    }
}