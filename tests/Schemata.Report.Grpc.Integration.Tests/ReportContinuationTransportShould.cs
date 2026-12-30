using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Grpc.Core;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Common;
using Schemata.Report.Foundation.Queries;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Testing;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;
using Xunit;
using static Schemata.Report.Testing.ReportTenantContinuationScenario;

namespace Schemata.Report.Grpc.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public sealed class ReportContinuationTransportShould
{
    [Fact]
    public async Task Resume_Http_Token_Resize_And_Reject_Cross_Target_Over_Grpc() {
        await using var fixture = new SnapshotRelationFixture();
        await fixture.CreateAsync();
        using var client = fixture.CreateClient();
        using var issued = await client.GetAsync("/v1/reports/A/snapshots/daily:read?page_size=1");
        issued.EnsureSuccessStatusCode();
        var firstToken = (await issued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("next_page_token").GetString();
        Assert.NotNull(firstToken);
        var resized = await ReadGrpc(fixture, new() { CanonicalName = "reports/A/snapshots/daily", PageSize = 0, PageToken = firstToken });
        Assert.Equal(new long?[] { 2, 3 }, resized.Rows.Select(row => row.Fields["value"].IntValue));
        Assert.True(string.IsNullOrEmpty(resized.NextPageToken));
        var grpcValues = new List<long?>();
        string? token = null;
        do {
            var page = await ReadGrpc(fixture, new() { CanonicalName = "reports/A/snapshots/daily", PageSize = 1, PageToken = token });
            grpcValues.AddRange(page.Rows.Select(row => row.Fields["value"].IntValue));
            token = page.NextPageToken;
        } while (token is not null);
        Assert.Equal(new long?[] { 1, 2, 3 }, grpcValues);
        var error = await Assert.ThrowsAsync<RpcException>(() => ReadGrpc(fixture, new() {
            CanonicalName = "reports/B/snapshots/daily", PageSize = 1, PageToken = firstToken,
        }));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Theory]
    [InlineData("subject")]
    [InlineData("tenant")]
    public async Task Reject_Changed_Server_Caller_Context_Over_Grpc(string changed) {
        await using var fixture = Create();
        await fixture.CreateAsync();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Add(SubjectHeader, "alice");
        client.DefaultRequestHeaders.Add(TenantHeader, FirstTenant);
        using var issued = await client.GetAsync("/v1/reports/A/snapshots/daily:read?page_size=1");
        issued.EnsureSuccessStatusCode();
        var token = (await issued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("next_page_token").GetString();
        Assert.NotNull(token);
        var grpcContinued = await ReadGrpc(fixture, new() {
            CanonicalName = "reports/A/snapshots/daily", PageSize = 1, PageToken = token,
        }, new Metadata { { SubjectHeader, "alice" }, { TenantHeader, FirstTenant } });
        Assert.Equal(2L, Assert.Single(grpcContinued.Rows).Fields["value"].IntValue);
        var subject = changed == "subject" ? "bob" : "alice";
        var tenant = changed == "tenant" ? SecondTenant : FirstTenant;
        var error = await Assert.ThrowsAsync<RpcException>(() => ReadGrpc(fixture, new() {
            CanonicalName = "reports/A/snapshots/daily", PageSize = 1, PageToken = token,
        }, new Metadata { { SubjectHeader, subject }, { TenantHeader, tenant } }));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    private static async Task<ReadSnapshotGrpcResponse> ReadGrpc(SnapshotRelationFixture fixture, ReadSnapshotRequest request, Metadata? headers = null) {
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
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(headers), request);
        return await call.ResponseAsync;
    }
}
