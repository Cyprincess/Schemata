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
namespace Schemata.Report.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class CallerContinuationShould
{
    private const string Snapshot = "reports/A/snapshots/daily";

    [Fact]
    public async Task Shares_Name_Only_Caller_Binding_Across_HTTP_Grpc_And_Local_Reads() {
        var keys = Directory.CreateTempSubdirectory("report-caller-");
        try {
            await using var fixture = Fixture(keys);
            await fixture.CreateAsync();
            using var client = fixture.CreateClient();
            client.DefaultRequestHeaders.Add("X-Test-Caller", "alice");
            using var first = await client.GetAsync("/v1/" + Snapshot + ":read?page_size=1");
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var page = await first.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(1, Assert.Single(page.GetProperty("rows").EnumerateArray()).GetProperty("value").GetInt32());
            var token = page.GetProperty("next_page_token").GetString()!;
            var second = await ReadGrpc(fixture, token, "alice-shadow");
            Assert.Equal(2L, Assert.Single(second.Rows).Fields["value"].IntValue);
            using var scope = fixture.Services.CreateScope();
            var handler = scope.ServiceProvider.GetRequiredService<ReadSnapshotHandler<SchemataReportSnapshot>>();
            var third = await handler.HandleAsync(Request(Principal("alice"), second.NextPageToken), new AdviceContext(fixture.Services));
            Assert.Equal(3, Value(Assert.Single(third.Rows)));
            Assert.Null(third.NextPageToken);
        } finally { keys.Delete(true); }
    }

    [Theory]
    [InlineData("bob")]
    [InlineData("anonymous")]
    public async Task Rejects_Grpc_Continuation_Resumption_By_Other_Callers(string caller) {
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
            var error = await Assert.ThrowsAsync<RpcException>(() => ReadGrpc(fixture, token, caller));
            Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        } finally { keys.Delete(true); }
    }

    private static ReadSnapshotRequest Request(ClaimsPrincipal principal, string? token = null) => new() {
        CanonicalName = Snapshot, PageSize = 1, PageToken = token, Principal = principal,
    };

    private static int Value(System.Collections.Generic.IReadOnlyDictionary<string, object?> row) => ((JsonElement)row["value"]!).GetInt32();

    private static async Task<ReadSnapshotGrpcResponse> ReadGrpc(SnapshotRelationFixture fixture, string token, string caller) {
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(ReadSnapshotRequest));
        model.Add(typeof(ReadSnapshotGrpcResponse), true);
        var descriptor = ResourceNameDescriptor.ForType<SchemataReportSnapshot>();
        var method = new Method<ReadSnapshotRequest, ReadSnapshotGrpcResponse>(MethodType.Unary,
            GrpcResourceNaming.ServiceFullName(typeof(SchemataReportSnapshot)),
            GrpcResourceNaming.CustomMethodName(descriptor, "read"),
            GrpcMarshallers.Create<ReadSnapshotRequest>(model), GrpcMarshallers.Create<ReadSnapshotGrpcResponse>(model));
        using var channel = fixture.CreateGrpcChannel();
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null,
            new(new Metadata { { "x-test-caller", caller } }), new() { CanonicalName = Snapshot, PageSize = 1, PageToken = token });
        return await call.ResponseAsync;
    }

}
