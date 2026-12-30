using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Report.Foundation;
using Schemata.Report.Foundation.Handlers;
using Schemata.Report.Foundation.Queries;
using Schemata.Report.Grpc;
using Schemata.Report.Testing;
using static Schemata.Report.Testing.ReportCallerScenario;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;
using Xunit;

using Schemata.Abstractions.Advisors;
namespace Schemata.Report.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class CallerContinuationShould
{
    private const string Snapshot = "reports/A/snapshots/daily";

    [Theory]
    [InlineData("bob")]
    [InlineData("anonymous")]
    public async Task Rejects_HTTP_Continuation_Resumption_By_Other_Callers(string caller) {
        var keys = Directory.CreateTempSubdirectory("report-caller-");
        try {
            await using var fixture = Fixture(keys);
            await fixture.CreateAsync();
            using var client = fixture.CreateClient();
            client.DefaultRequestHeaders.Add("X-Test-Caller", "alice");
            using var first = await client.GetAsync("/v1/" + Snapshot + ":read?page_size=1");
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var page = await first.Content.ReadFromJsonAsync<JsonElement>();
            var token = page.GetProperty("next_page_token").GetString()!;
            client.DefaultRequestHeaders.Remove("X-Test-Caller");
            client.DefaultRequestHeaders.Add("X-Test-Caller", caller);
            using var rejected = await client.GetAsync("/v1/" + Snapshot + ":read?page_size=1&page_token=" + Uri.EscapeDataString(token));
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            var body = await rejected.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("INVALID_ARGUMENT", body.GetProperty("error").GetProperty("status").GetString());
        } finally { keys.Delete(true); }
    }

}
