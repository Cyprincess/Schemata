using Schemata.Report.Testing;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Report.Foundation;
using Schemata.Report.Skeleton;
using Schemata.Resource.Foundation;
using Schemata.Scheduling.Skeleton;
using Xunit;

using Schemata.Report.Skeleton.Models;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Handlers;
using Schemata.Report.Foundation.Snapshots;
using Schemata.Report.Foundation.Jobs;
using Schemata.Report.Skeleton.Entities;

using Schemata.Abstractions.Advisors;
namespace Schemata.Report.Foundation.Integration.Tests;

public class ReportGenerationHandlerShould
{
    [Fact]
    public async Task Generate_Async_Returns_Pending_Operation() {
        JobContext? context = null;
        var scheduler  = ReportTestHost.CreateScheduler((triggerContext, _) => context = triggerContext);
        var operations = new Mock<IOperationService>(MockBehavior.Strict);
        using var provider = ReportTestHost.Create(
            ReportTestHost.CreateDriver(ReportTestRows.Create(1)),
            configure: services => {
                ReportTestHost.RegisterScheduler(services, scheduler);
                services.AddSingleton(operations.Object);
                services.AddScoped<GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();
            });
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();

        var request = GenerateRequest(persist: true);
        var result = await handler.HandleAsync(request, new(scope.ServiceProvider), default);

        Assert.False(result.Done);
        Assert.NotNull(context);
        Assert.Equal("generate", context!.Method);
        Assert.NotNull(context.ArgsJson);
        var replayed = Assert.IsType<ReportRequest>(
            JsonSerializer.Deserialize<ReportRequest>(context.ArgsJson!, SchemataJson.Default));
        Assert.True(replayed.Persist);
        Assert.Equal(ReportTestHost.TestReportName, replayed.Name);
        Assert.NotNull(replayed.Query);
        var source = Assert.Single(replayed.Query!.Sources);
        Assert.Equal(("r", "rows"), (source.Alias, source.Name));
        scheduler.Verify(
            value => value.TriggerAsync<ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>(
                It.IsAny<JobContext>(),
                It.IsAny<AdviceContext>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        operations.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Generate_Async_Maps_Operation_From_Server_Returned_Row_And_Propagates_Errors() {
        var serverDue = new DateTime(2026, 6, 1, 12, 30, 0, DateTimeKind.Utc);
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        JobContext? staged = null;
        scheduler.Setup(value => value.TriggerAsync<ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>(
                     It.IsAny<JobContext>(),
                     It.IsAny<AdviceContext>(),
                     It.IsAny<CancellationToken>()))
                 .Returns((JobContext ctx, AdviceContext _, CancellationToken _) => {
                     staged = ctx;
                     return Task.FromResult(new Schemata.Scheduling.Skeleton.Entities.SchemataJobExecution {
                         Uid           = Guid.NewGuid(),
                         Name          = "server-assigned-report",
                         CanonicalName = "operations/server-assigned-report",
                         Method        = "generate",
                         State         = Schemata.Scheduling.Skeleton.Entities.ExecutionState.Pending,
                         StartTime     = serverDue,
                         CreateTime    = serverDue,
                     });
                 });
        using var provider = ReportTestHost.Create(
            ReportTestHost.CreateDriver(ReportTestRows.Create(1)),
            configure: services => {
                services.AddSingleton(scheduler.Object);
                services.AddScoped<GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();
            });
        using var scope   = provider.CreateScope();
        var       advice  = new AdviceContext(scope.ServiceProvider);
        var       handler = scope.ServiceProvider.GetRequiredService<GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();

        var result = await handler.HandleAsync(GenerateRequest(persist: true), advice, default);

        Assert.NotNull(staged);
        Assert.NotEqual($"operations/{staged.ExecutionUid:n}", result.CanonicalName);
        Assert.Equal("operations/server-assigned-report", result.CanonicalName);
        Assert.Equal("server-assigned-report", result.Name);
        Assert.Equal(serverDue, result.Metadata?.StartTime);
        Assert.False(result.Done);

        var writeFailure = new InvalidOperationException("write rejected");
        scheduler.Setup(value => value.TriggerAsync<ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>(
                     It.IsAny<JobContext>(), advice, It.IsAny<CancellationToken>()))
                 .ThrowsAsync(writeFailure);
        Assert.Same(writeFailure, await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.HandleAsync(GenerateRequest(persist: true), advice, default)));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        scheduler.Setup(value => value.TriggerAsync<ReportGenerationJob<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>(
                     It.IsAny<JobContext>(), advice, cts.Token))
                 .ThrowsAsync(new OperationCanceledException(cts.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            handler.HandleAsync(GenerateRequest(persist: true), advice, cts.Token));
    }

    [Fact]
    public async Task Generate_Async_Without_Scheduler_Throws_Precondition_Without_Running_Synchronously() {
        var driver     = new Mock<Schemata.Insight.Skeleton.Drivers.ISourceDriver>(MockBehavior.Strict);
        var operations = new Mock<IOperationService>(MockBehavior.Strict);
        using var provider = ReportTestHost.Create(
            driver,
            configure: services => {
                services.AddSingleton(operations.Object);
                services.AddScoped<GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();
            });
        using var scope   = provider.CreateScope();
        var       handler = scope.ServiceProvider.GetRequiredService<GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();

        var error = await Assert.ThrowsAsync<FailedPreconditionException>(() =>
            handler.HandleAsync(GenerateRequest(persist: true, sync: false), new(scope.ServiceProvider), default));

        Assert.Equal(412, error.Code);
        driver.VerifyNoOtherCalls();
        operations.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Generate_With_Name_And_Query_Throws_InvalidArgument() {
        using var provider = new ServiceCollection().AddDispatch().BuildServiceProvider();
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;
        var handler = new GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(
            services.GetRequiredService<IRequestExecutor>(),
            services);
        var request = GenerateRequest();
        request.Name = "reports/daily";

        await Assert.ThrowsAsync<InvalidArgumentException>(async () => {
            await handler.HandleAsync(request, new(services), default);
        });
    }

    [Fact]
    public async Task Generate_Without_Operation_Service_Throws_FailedPrecondition() {
        using var provider = new ServiceCollection().AddDispatch().BuildServiceProvider();
        using var scope = provider.CreateScope();
        var services = scope.ServiceProvider;
        var handler = new GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(
            services.GetRequiredService<IRequestExecutor>(),
            services);

        var previous = CultureInfo.CurrentUICulture;
        try {
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            var exception = await Assert.ThrowsAsync<FailedPreconditionException>(() =>
                handler.HandleAsync(GenerateRequest(sync: true), new(services), default));

            Assert.Equal("Report generation requires an operation service.", exception.Message);
        } finally {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public async Task Generate_Request_Flows_Through_Collection_Method_Pipeline() {
        var handler = new PipelineHandler();
        var request = new GenerateReportRequest { Name = "reports/daily" };
        await using var host = new WebAppFactory(services =>
            services.AddKeyedSingleton<IRequestHandler<GenerateReportRequest, Operation>>((typeof(SchemataReport), "generate"), handler));
        await using var scope = host.Services.CreateAsyncScope();
        var operation = scope.ServiceProvider.GetRequiredService<ResourceMethodOperationHandler<SchemataReport, GenerateReportRequest, Operation>>();

        var response = await operation.InvokeAsync("generate", null, request, null, default);

        Assert.Same(request, handler.Request);
        Assert.Same(response, handler.Response);
    }

    private static GenerateReportRequest GenerateRequest(bool persist = false, bool sync = false) {
        return new() {
            Name    = persist ? ReportTestHost.TestReportName : null,
            Persist = persist,
            Sync    = sync,
            Query   = new() { Sources = [new() { Alias = "r", Name = "rows" }] },
        };
    }

    private sealed class PipelineHandler : IRequestHandler<GenerateReportRequest, Operation>
    {
        internal GenerateReportRequest? Request { get; private set; }

        internal Operation Response { get; } = new();

        public Task<Operation> HandleAsync(
            GenerateReportRequest request,
            AdviceContext context,
            CancellationToken ct = default
        ) {
            Request = request;
            return Task.FromResult(Response);
        }
    }


}
