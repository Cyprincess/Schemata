using System;
using System.Linq;
using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using static Schemata.Abstractions.SchemataConstants;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Report.Foundation;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Testing;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton.Advisors;
using Schemata.Security.Skeleton;
using Xunit;

using Schemata.Report.Skeleton.Models;
using Schemata.Report.Foundation.Queries;
using Schemata.Report.Skeleton.Entities;

namespace Schemata.Report.Foundation.Integration.Tests;

public sealed class ReportAuthorizationRegistrationShould
{
    [Fact]
    public async Task Standalone_Generate_Requires_Its_Own_Permission() {
        using var provider = ReportTestHost.Create(ReportTestHost.CreateDriver(ReportTestRows.Create(1)), configure: services => {
            services.Configure<SchemataSecurityOptions>(_ => { });
            services.AddScoped<IPermissionResolver, DefaultPermissionResolver>();
            services.AddScoped<IPermissionMatcher, DefaultPermissionMatcher>();
            new SchemataReportBuilder<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(new(), services).WithAuthorization();
        });
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

        await Assert.ThrowsAsync<PermissionDeniedException>(() => Generate("schemata-report.run"));
        var failure = await Assert.ThrowsAsync<FailedPreconditionException>(() => Generate("schemata-report.generate"));
        Assert.Equal("REPORT_SCHEDULER_REQUIRED", Assert.Single(failure.Details!.OfType<ErrorInfoDetail>()).Reason);

        Task<Operation> Generate(string permission) {
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new("role", permission)], "test"));
            return dispatcher.SendAsync<ResourceMethodRequest<SchemataReport, GenerateReportRequest, Operation>, Operation>(
                new(Verbs.Generate, null, new() { Query = ReportTestHost.InlineRequest().Query }, principal));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Report_Policy_Uses_Operation_Targets_And_Requires_Authentication_Only_When_Enabled(bool authenticate) {
        var resolver = new Mock<IPermissionResolver>(MockBehavior.Strict);
        resolver.Setup(value => value.Resolve(Verbs.Run, typeof(SchemataReport))).Returns("reports.run");
        resolver.Setup(value => value.Resolve(Verbs.Generate, typeof(SchemataReport))).Returns("reports.generate");
        resolver.Setup(value => value.Resolve(Verbs.Read, typeof(SchemataReportSnapshot))).Returns("snapshots.read");
        var matcher = new Mock<IPermissionMatcher>(MockBehavior.Strict);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("name", "caller")], "test"));
        matcher.Setup(value => value.IsMatch(principal, "reports.run")).Returns(true);
        matcher.Setup(value => value.IsMatch(principal, "snapshots.read")).Returns(true);
        using var provider = ReportTestHost.Create(ReportTestHost.CreateDriver(ReportTestRows.Create(1)), configure: services => {
            var reports = new SchemataReportBuilder<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>(new(), services);
            reports.WithAuthorization();
            if (authenticate) reports.WithAuthentication();
            services.AddSingleton(resolver.Object);
            services.AddSingleton(matcher.Object);
        });
        using var scope = provider.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        const string report = "reports/daily";
        const string snapshot = "reports/daily/snapshots/latest";
        await Assert.ThrowsAsync<NotFoundException>(() => Read(principal));
        Assert.Single((await Run(principal)).Response.Rows);
        if (authenticate) {
            await Assert.ThrowsAsync<UnauthenticatedException>(() => Run(null));
            await Assert.ThrowsAsync<UnauthenticatedException>(Generate);
            await Assert.ThrowsAsync<UnauthenticatedException>(() => Read(null));
        } else {
            await Assert.ThrowsAsync<PermissionDeniedException>(() => Run(null));
            var generationDenial = await Assert.ThrowsAsync<PermissionDeniedException>(Generate);
            Assert.Equal(report, Assert.Single(generationDenial.Details!.OfType<ResourceInfoDetail>()).ResourceName);
            var readDenial = await Assert.ThrowsAsync<PermissionDeniedException>(() => Read(null));
            Assert.Equal(snapshot, Assert.Single(readDenial.Details!.OfType<ResourceInfoDetail>()).ResourceName);
        }

        resolver.Verify(value => value.Resolve(Verbs.Run, typeof(SchemataReport)), Times.Exactly(authenticate ? 1 : 2));
        resolver.Verify(value => value.Resolve(Verbs.Generate, typeof(SchemataReport)), Times.Exactly(authenticate ? 0 : 1));
        resolver.Verify(value => value.Resolve(Verbs.Read, typeof(SchemataReportSnapshot)), Times.Exactly(authenticate ? 1 : 2));

        Task<ReportResult> Run(ClaimsPrincipal? caller) => dispatcher.SendAsync<ResourceMethodRequest<SchemataReport, RunReportRequest, ReportResult>, ReportResult>(
            new(Verbs.Run, report, new(ReportTestHost.InlineRequest(), null), caller));

        Task<Operation> Generate() => dispatcher.SendAsync<ResourceMethodRequest<SchemataReport, GenerateReportRequest, Operation>, Operation>(
            new(Verbs.Generate, report, new() { Name = "daily" }, null));

        Task<ReadSnapshotResponse> Read(ClaimsPrincipal? caller) => dispatcher.SendAsync<ReadSnapshotRequest, ReadSnapshotResponse>(
            new() { Name = snapshot, Principal = caller });
    }

    [Fact]
    public async Task Anonymous_Run_Reaches_The_Registered_Report_Handler_Without_Permission_Checks() {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(new Mock<IPermissionResolver>(MockBehavior.Strict).Object);
        builder.Services.AddSingleton(new Mock<IPermissionMatcher>(MockBehavior.Strict).Object);
        var handler = new Mock<IRequestHandler<RunReportRequest, ReportResult>>(MockBehavior.Strict);
        handler.Setup(value => value.HandleAsync(It.Is<RunReportRequest>(request => request.Request.Name == "daily"),
            It.IsAny<Schemata.Abstractions.Advisors.AdviceContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReportResult { Snapshot = "reports/daily/snapshots/result" });
        builder.Services.AddScoped(_ => handler.Object);
        builder.UseSchemata(schema => schema.UseReport<AnonymousReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>()
            .WithAuthentication().WithAuthorization());
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var result = await dispatcher.SendAsync<ResourceMethodRequest<AnonymousReport, RunReportRequest, ReportResult>, ReportResult>(
            new(Verbs.Run, "reports/daily", new(new() { Name = "daily" }, null), null));

        Assert.Equal("reports/daily/snapshots/result", result.Snapshot);
        handler.Verify(value => value.HandleAsync(It.IsAny<RunReportRequest>(),
            It.IsAny<Schemata.Abstractions.Advisors.AdviceContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Anonymous(Verbs.Run)]
    [Schemata.Abstractions.Entities.CanonicalName("reports/{report}")]
    [System.ComponentModel.DisplayName("Report")]
    public sealed class AnonymousReport : SchemataReport;
}
