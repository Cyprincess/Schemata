using Schemata.Report.Testing;
using System;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation;
using Schemata.Report.Skeleton;
using Schemata.Scheduling.Skeleton;
using static Schemata.Abstractions.SchemataConstants;
using Xunit;

using Schemata.Report.Skeleton.Models;
using Schemata.Report.Foundation.Handlers;
using Schemata.Report.Skeleton.Advisors;
using Schemata.Report.Skeleton.Entities;

namespace Schemata.Report.Foundation.Integration.Tests;

public class ReportEntryEquivalenceShould
{
    [Fact]
    public async Task Run_Facade_Continues_Command_Context_Into_Report_Advisors() {
        var commandAdvisor = new RecordingRunCommandAdvisor();
        var reportAdvisor  = new RecordingReportAdvisor();
        using var provider = ReportTestHost.Create(
            ReportTestHost.CreateDriver(ReportTestRows.Create(1)),
            configure: services => {
                services.AddSingleton<IRequestPipelineAdvisor<RunReportRequest, ReportResult>>(commandAdvisor);
                services.AddSingleton<IReportGenerateAdvisor>(reportAdvisor);
            });
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));

        var result = await provider.GetRequiredService<IReportService>()
                                   .RunAsync(ReportTestHost.InlineRequest(), principal);

        Assert.Single(result.Response.Rows);
        Assert.Same(principal, commandAdvisor.Principal);
        Assert.Same(commandAdvisor.Context, reportAdvisor.Context);
    }


    [Fact]
    public async Task Generate_Facade_Dispatches_Wire_Command_To_Scheduler() {
        GenerateReportRequest? dispatched = null;
        var commandAdvisor = new Mock<IRequestPipelineAdvisor<GenerateReportRequest, Operation>>();
        commandAdvisor.SetupGet(value => value.Order).Returns(0);
        commandAdvisor.Setup(value => value.AdviseAsync(
                                  It.IsAny<AdviceContext>(),
                                  It.IsAny<GenerateReportRequest>(),
                                  It.IsAny<RequestHandlerContinuation<Operation>>(),
                                  It.IsAny<CancellationToken>()))
                      .Returns((AdviceContext _, GenerateReportRequest request, RequestHandlerContinuation<Operation> next, CancellationToken ct) => {
                          dispatched = request;
                          return next(ct);
                      });
        JobContext? staged = null;
        var scheduler = ReportTestHost.CreateScheduler((context, _) => staged = context);
        var operations = new Mock<IOperationService>(MockBehavior.Strict);
        using var provider = ReportTestHost.Create(
            ReportTestHost.CreateDriver(ReportTestRows.Create(1)),
            configure: services => {
                services.AddSingleton(commandAdvisor.Object);
                ReportTestHost.RegisterScheduler(services, scheduler);
                services.AddSingleton(operations.Object);
            });
        var request = ReportTestHost.InlineRequest(persist: true);

        var operation = await provider.GetRequiredService<IReportService>().GenerateAsync(request);

        Assert.NotNull(dispatched);
        Assert.Same(request.Query, dispatched.Query);
        Assert.True(dispatched.Persist);
        Assert.False(dispatched.Sync);
        Assert.Null(dispatched.Principal);
        Assert.NotNull(staged);
        Assert.Equal(Verbs.Generate, staged.Method);
        Assert.NotNull(staged.ExecutionUid);
        Assert.Equal($"operations/{staged.ExecutionUid!.Value:n}", operation.CanonicalName);
    }



    private sealed class RecordingRunCommandAdvisor : IRequestPipelineAdvisor<RunReportRequest, ReportResult>
    {
        public int Order => 0;

        public AdviceContext? Context { get; private set; }

        public ClaimsPrincipal? Principal { get; private set; }

        public Task<ReportResult> AdviseAsync(
            AdviceContext                           ctx,
            RunReportRequest                        request,
            RequestHandlerContinuation<ReportResult> next,
            CancellationToken                       ct = default) {
            Context   = ctx;
            Principal = request.Principal;
            return next(ct);
        }
    }

    private sealed class RecordingReportAdvisor : IReportGenerateAdvisor
    {
        public int Order => 0;

        public AdviceContext? Context { get; private set; }

        public Task<AdviseResult> AdviseAsync(
            AdviceContext         ctx,
            ReportGenerateContext context,
            CancellationToken     ct = default
        ) {
            Context = ctx;
            return Task.FromResult(AdviseResult.Continue);
        }
    }

}
