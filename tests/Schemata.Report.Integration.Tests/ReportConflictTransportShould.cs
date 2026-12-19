using System;
using Microsoft.AspNetCore.Builder;
using Schemata.Report.Integration.Tests.Fixtures;
using Schemata.Report.Skeleton.Entities;
using Xunit;

namespace Schemata.Report.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class ReportConflictTransportShould
{
    [Fact]
    public void Reject_Second_Triple_At_Registration_With_Http_And_Grpc_Selected() {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => {
            schema.UseReport().MapHttp().MapGrpc();

            var error = Assert.Throws<InvalidOperationException>(() =>
                schema.UseReport<ConflictingReport, SchemataReportSnapshot, SchemataReportSnapshotChunk>()
                      .MapHttp().MapGrpc());

            Assert.Contains(typeof(ConflictingReport).FullName!, error.Message, StringComparison.Ordinal);
        });
    }
}
