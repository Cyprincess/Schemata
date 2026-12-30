using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Schemata.Report.Skeleton.Models;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Report.Foundation.Tests;

public sealed class ReportGenerationJobShould
{
    [Fact]
    public async Task Job_Replays_Request_From_ArgsJson() {
        var executor = new Mock<IRequestExecutor>(MockBehavior.Strict);
        var caller = CreateContext(executor);
        var context = new JobContext { ArgsJson = Args(persist: true) };
        using var cancellation = new CancellationTokenSource();
        var ct = cancellation.Token;
        executor.Setup(value => value.ExecuteAsync<RunReportRequest, ReportResult>(
                It.Is<RunReportRequest>(request => request.Request.Persist && request.Request.Name == "test-report"
                    && request.Request.Query != null && request.Request.Query.Sources[0].Alias == "r"
                    && request.Request.Query.Sources[0].Name == "rows" && request.Principal == null
                    && request.Kind == ReportRunKind.ImmediatePersisted), caller, ct))
            .ReturnsAsync(new ReportResult());

        await CreateJob().ExecuteAsync(context, caller, ct);

        executor.VerifyAll();
        executor.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, "snapshot")]
    [InlineData(true, "SNAPSHOT")]
    public async Task Job_Writes_Snapshot_Ref_Using_Host_Json_When_Configured(bool configureJson, string property) {
        var executor = new Mock<IRequestExecutor>(MockBehavior.Strict);
        executor.Setup(value => value.ExecuteAsync<RunReportRequest, ReportResult>(
                It.IsAny<RunReportRequest>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportResult { Snapshot = "reports/daily/snapshots/s1" });
        var json = configureJson ? new JsonSerializerOptions(SchemataJson.Default) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper } : SchemataJson.Default;
        var execution = new SchemataJobExecution();

        await CreateJob().ExecuteAsync(new() { ArgsJson = Args(persist: true), Execution = execution }, CreateContext(executor, json), default);

        using var output = JsonDocument.Parse(Assert.IsType<string>(execution.Output));
        var snapshot = Assert.Single(output.RootElement.EnumerateObject());
        Assert.Equal(property, snapshot.Name);
        Assert.Equal("reports/daily/snapshots/s1", snapshot.Value.GetString());
    }

    [Fact]
    public async Task Ephemeral_Output_Respects_MaxInlineRows() {
        var executor = new Mock<IRequestExecutor>(MockBehavior.Strict);
        var result = new ReportResult();
        var row = new System.Collections.Generic.Dictionary<string, object?>();
        result.Response.Rows = [row, row, row];
        executor.Setup(value => value.ExecuteAsync<RunReportRequest, ReportResult>(
                It.IsAny<RunReportRequest>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        var execution = new SchemataJobExecution();

        var error = await Assert.ThrowsAsync<ReportException>(() => CreateJob(maxInlineRows: 2)
            .ExecuteAsync(new() { ArgsJson = Args(), Execution = execution }, CreateContext(executor), default));

        Assert.Equal("INLINE_ROW_LIMIT", error.Reason);
        Assert.Contains("Persist=true", error.Message, StringComparison.Ordinal);
        Assert.Null(execution.Output);
    }

    [Fact]
    public async Task Job_Malformed_ArgsJson_Throws_Without_Mutating_Execution() {
        var executor = new Mock<IRequestExecutor>(MockBehavior.Strict);
        var execution = new SchemataJobExecution { State = ExecutionState.Running };

        await Assert.ThrowsAsync<JsonException>(() => CreateJob()
            .ExecuteAsync(new() { ArgsJson = "{bad", Execution = execution }, CreateContext(executor), default));

        Assert.Equal(ExecutionState.Running, execution.State);
        Assert.Null(execution.Output);
        executor.VerifyNoOtherCalls();
    }

    private static string Args(bool persist = false) => JsonSerializer.Serialize(new ReportRequest {
        Name = persist ? "test-report" : null, Persist = persist, Query = new() { Sources = [new() { Alias = "r", Name = "rows" }] },
    }, SchemataJson.Default);

    private static AdviceContext CreateContext(Mock<IRequestExecutor> executor, JsonSerializerOptions? options = null) {
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        services.Setup(value => value.GetService(typeof(IRequestExecutor))).Returns(executor.Object);
        services.Setup(value => value.GetService(typeof(IOptions<JsonSerializerOptions>))).Returns(Options.Create(options ?? SchemataJson.Default));
        return new(services.Object);
    }

    private static ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk> CreateJob(int maxInlineRows = 10) =>
        new(Options.Create(new SchemataReportOptions { MaxInlineRows = maxInlineRows }));
}
