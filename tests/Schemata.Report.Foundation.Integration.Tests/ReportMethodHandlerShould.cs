using System;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Handlers;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Models;
using Schemata.Report.Testing;
using Schemata.Scheduling.Skeleton;
using Xunit;

namespace Schemata.Report.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class ReportMethodHandlerShould
{
    [Fact]
    public async Task Generate_Sync_Persisted_Uses_Operations_And_Host_Json_Without_Resolving_Scheduler() {
        var state = new ReportPersistenceState();
        var driver = ReportTestHost.CreateDriver(ReportTestRows.Create(1));
        var principal = new ClaimsPrincipal(new ClaimsIdentity("test"));
        var operations = new Mock<IOperationService>();
        string? output = null;
        operations.Setup(service => service.ExecuteAsync(
                      "generate", It.IsAny<Func<Operation, CancellationToken, ValueTask<string?>>>(), It.IsAny<CancellationToken>()))
                  .Returns(async (string method, Func<Operation, CancellationToken, ValueTask<string?>> execute, CancellationToken ct) => {
                      output = await execute(new() { Name = "consumer-inline", CanonicalName = "operations/consumer-inline" }, ct);
                      return new() { Done = true };
                  });

        var run = new Mock<IRequestRoute<RunReportRequest, ReportResult>>(MockBehavior.Strict);
        run.Setup(route => route.InvokeAsync(It.IsAny<RunReportRequest>(), It.IsAny<AdviceContext>(),
                It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>(), null, null))
            .Returns((RunReportRequest input, AdviceContext context, AdviceContext? parent, CancellationToken ct,
                      RequestHandlerBoundary<RunReportRequest, ReportResult>? _, ResourceDispatchExecution? _) => {
                Assert.NotNull(parent);
                Assert.Same(parent.ServiceProvider, context.ServiceProvider);
                return RequestTail.InvokeAsync<RunReportRequest, ReportResult>(input, ReportConstants.Handlers.Default, context, ct);
            });
        using var provider = ReportTestHost.Create(driver, state, configure: services => {
            services.AddSingleton(operations.Object);
            services.AddSingleton(run.Object);
            services.AddScoped<IScheduler>(_ => throw new InvalidOperationException("Synchronous generation resolved the scheduler."));
            services.Configure<JsonSerializerOptions>(json => json.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseUpper);
        });
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<GenerateHandler<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>>();
        var report = ReportTestHost.InlineRequest(persist: true);
        var request = new GenerateReportRequest {
            Name      = report.Name,
            Query     = report.Query,
            Persist   = true,
            Sync      = true,
            Principal = principal,
        };

        await handler.HandleAsync(request, new(scope.ServiceProvider), default);

        var snapshot = Assert.Single(state.Snapshots);
        Assert.Equal("operations/consumer-inline", snapshot.Operation);
        Assert.NotNull(output);
        using var terminal = JsonDocument.Parse(output);
        Assert.Equal(snapshot.CanonicalName, terminal.RootElement.GetProperty("SNAPSHOT").GetString());
        run.VerifyAll();
        operations.Verify(service => service.ExecuteAsync(
            "generate", It.IsAny<Func<Operation, CancellationToken, ValueTask<string?>>>(), It.IsAny<CancellationToken>()), Times.Once);
        driver.Verify(value => value.ExecuteAsync(
                          It.IsAny<SubPlan>(),
                          It.IsAny<QueryInsightRequest>(),
                          principal,
                          It.IsAny<CancellationToken>()),
                      Times.Once);
    }
}
