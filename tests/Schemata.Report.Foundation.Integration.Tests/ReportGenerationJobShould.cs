using Schemata.Report.Testing;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Dispatch;
using Schemata.Report.Foundation;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Skeleton;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

using Schemata.Report.Skeleton.Models;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;

using Schemata.Abstractions.Advisors;
namespace Schemata.Report.Foundation.Integration.Tests;

public class ReportGenerationJobShould
{
    [Fact]
    public async Task Generate_Persists_Pending_Row_And_Returns_Addressable_Operation() {
        JobContext?           context   = null;
        SchemataJobExecution? triggered = null;
        var scheduler = ReportTestHost.CreateScheduler((triggerContext, execution) => {
            context   = triggerContext;
            triggered = execution;
        });
        using var provider = ReportTestHost.Create(
            ReportTestHost.CreateDriver(ReportTestRows.Create(1)),
            configure: services => ReportTestHost.RegisterScheduler(services, scheduler));
        var service = provider.GetRequiredService<IReportService>();

        var operation = await service.GenerateAsync(ReportTestHost.InlineRequest());

        Assert.NotNull(triggered);
        Assert.NotNull(context);
        var uid = Assert.IsType<Guid>(context.ExecutionUid);
        Assert.Equal(uid, triggered!.Uid);
        Assert.Equal($"operations/{triggered.Uid:n}", operation.CanonicalName);
        Assert.False(operation.Done);
        Assert.Equal("generate", context.Method);
        scheduler.Verify(
            value => value.TriggerAsync<ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>(
                It.IsAny<JobContext>(),
                It.IsAny<AdviceContext>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Job_Stops_At_Chunk_Boundary_On_Cancelled() {
        var uid = Guid.NewGuid();
        var state = new ReportPersistenceState {
            CancelAfterChunks = 2,
            Execution = new() {
                Uid   = uid,
                State = ExecutionState.Running,
            },
        };
        var capturedContext = new List<MessageContext>();
        var propagator = new Mock<IMessageContextPropagator>();
        propagator.Setup(p => p.Capture(It.IsAny<IDictionary<string, string?>>(), It.IsAny<IServiceProvider>()))
                  .Callback<IDictionary<string, string?>, IServiceProvider>((items, _) => items["tenant"] = "scope-tenant");
        var outbound = new Mock<IRequestDispatcher>(MockBehavior.Strict);
        using var provider = ReportTestHost.Create(
            ReportTestHost.CreateDriver(ReportTestRows.Create(8)),
            state,
            chunkSize: 2,
            configure: services => {
                services.AddSingleton(outbound.Object);
                services.AddSingleton(propagator.Object);
                services.AddScoped<IJobExecutionState>(_ => new StubJobExecutionState(state, capturedContext));
            });
        var job = CreateJob(provider);
        state.Execution.MessageContext = new() { ["tenant"] = "raw-row-tenant" };

        await using var scope = provider.CreateAsyncScope();
        await job.ExecuteAsync(new() {
            ExecutionUid = uid,
            ArgsJson     = JsonSerializer.Serialize(ReportTestHost.InlineRequest(persist: true), SchemataJson.Default),
            Execution    = state.Execution,
        }, new AdviceContext(scope.ServiceProvider), CancellationToken.None);

        Assert.NotEmpty(capturedContext);
        Assert.All(capturedContext, ctx => Assert.Equal("scope-tenant", ctx.Items["tenant"]));
        outbound.VerifyNoOtherCalls();
        Assert.Equal(ExecutionState.Cancelled, state.Execution!.State);
        Assert.Equal(SnapshotState.Cancelled, Assert.Single(state.Snapshots).State);
        Assert.Equal(2, state.Chunks.Count);

        var cancelledSnapshot = state.Snapshots[0];
        for (var index = 0; index < state.ChunkAddSequence.Count; index++) {
            var chunk = state.ChunkAddSequence[index];
            Assert.Equal(index, chunk.Index);
            Assert.Equal(cancelledSnapshot.Report, chunk.Report);
            Assert.Equal(cancelledSnapshot.Name, chunk.Snapshot);
            Assert.Equal(2, chunk.RowCount);
        }
    }

    [Fact]
    public async Task Job_Empty_Cancelled_Run_Settles_Cancelled_Not_Succeeded() {
        var uid = Guid.NewGuid();
        var state = new ReportPersistenceState {
            Execution = new() {
                Uid   = uid,
                State = ExecutionState.Cancelled,
            },
        };
        using var provider = ReportTestHost.Create(
            ReportTestHost.CreateDriver(ReportTestRows.Create(0)),
            state,
            chunkSize: 2,
            configure: services => services.AddScoped<IJobExecutionState>(_ => new StubJobExecutionState(state)));
        var job = CreateJob(provider);

        await job.ExecuteAsync(new() {
            ExecutionUid = uid,
            ArgsJson     = JsonSerializer.Serialize(ReportTestHost.InlineRequest(persist: true), SchemataJson.Default),
            Execution    = state.Execution,
        }, new AdviceContext(provider), CancellationToken.None);

        var snapshot = Assert.Single(state.Snapshots);
        Assert.Equal(SnapshotState.Cancelled, snapshot.State);
        Assert.Empty(state.Chunks);
    }

    [Fact]
    public void KeyResolver_Resolves_Closed_Generic() {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => schema.UseReport());
        using var app = builder.Build();
        var resolver = app.Services
                          .GetServices<IScheduledJobKeyResolver>()
                          .OfType<ReportJobKeyResolver<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>()
                          .Single();

        var type = resolver.ResolveType(ReportJobKeyResolver.Key);

        Assert.Equal(typeof(ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>), type);
        Assert.Equal(ReportJobKeyResolver.Key, resolver.ResolveKey(type!));
    }

    [Fact]
    public async Task Job_From_ArgsJson_Marks_Snapshot_ImmediatePersisted() {
        var state = new ReportPersistenceState();
        using var provider = ReportTestHost.Create(ReportTestHost.CreateDriver(ReportTestRows.Create(1)), state);
        var job = CreateJob(provider);

        await job.ExecuteAsync(new() {
            ArgsJson  = JsonSerializer.Serialize(ReportTestHost.InlineRequest(persist: true), SchemataJson.Default),
            Execution = new(),
        }, new AdviceContext(provider), CancellationToken.None);

        Assert.Equal(ReportRunKind.ImmediatePersisted, Assert.Single(state.Snapshots).RunKind);
    }

    [Fact]
    public async Task Job_From_Variable_Fire_Marks_Snapshot_Scheduled() {
        var state  = new ReportPersistenceState();
        var report = new SchemataReport { Name = "daily", CanonicalName = "reports/daily" };
        using var provider = ReportTestHost.Create(ReportTestHost.CreateDriver(ReportTestRows.Create(1)), state, report: report);
        var job = CreateJob(provider);

        await job.ExecuteAsync(new() {
            Variables = new Dictionary<string, string?> { ["report"] = "daily" },
            Execution = new(),
        }, new AdviceContext(provider), CancellationToken.None);

        Assert.Equal(ReportRunKind.Scheduled, Assert.Single(state.Snapshots).RunKind);
    }

    private static ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk> CreateJob(
        ServiceProvider provider
    ) {
        return new(provider.GetRequiredService<IOptions<SchemataReportOptions>>());
    }

    private sealed class StubJobExecutionState(ReportPersistenceState state, List<MessageContext>? observed = null) : IJobExecutionState
    {
        public ValueTask<bool> IsCancelledAsync(Guid uid, MessageContext message, CancellationToken ct = default) {
            observed?.Add(message);
            return ValueTask.FromResult(state.Execution?.State is ExecutionState.Cancelled);
        }
    }
}
