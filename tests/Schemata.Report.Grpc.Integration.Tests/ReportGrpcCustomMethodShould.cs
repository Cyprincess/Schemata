using System;
using System.Globalization;
using System.Threading;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Report.Skeleton;
using System.Linq;
using System.Net.Http.Json;
using Schemata.Report.Grpc;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Grpc;
using Schemata.Insight.Skeleton.Queries;
using System.Text.Json;
using System.Threading.Tasks;
using Grpc.Core;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Foundation.Queries;
using Schemata.Report.Skeleton.Models;
using Schemata.Report.Testing;
using Schemata.Report.Skeleton.Entities;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Transport.Grpc.Wire;
using Xunit;

namespace Schemata.Report.Grpc.Integration.Tests;

[Trait("Category", "Integration")]
public class ReportGrpcCustomMethodShould : IClassFixture<WebAppFactory>
{
    private const string ReportService = "Schemata.Report.Skeleton.Entities.ReportService";
    private const string SnapshotService = "Schemata.Report.Skeleton.Entities.SnapshotService";

    private readonly WebAppFactory _factory;

    public ReportGrpcCustomMethodShould(WebAppFactory factory) { _factory = factory; }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Report_Grpc_Only_Exposes_Generate_And_Read_With_Single_Or_Repeated_Mapping(bool repeatMap) {
        await using var host = new WebAppFactory(repeatMap ? "RepeatedReportGrpc" : "GrpcOnlyReport");
        using var channel = host.CreateGrpcChannel();
        var operation = await Invoke<GenerateReportRequest, Operation>(channel, ReportService, "GenerateReport",
            new() { Name = "dsl-records", Persist = true, Sync = true });

        Assert.True(operation.Done);
        var response = operation.Response;
        Assert.NotNull(response);
        var payload = response.Output;
        Assert.NotNull(payload);
        var output = JsonSerializer.Deserialize<ReportOperationOutput>(payload, SchemataJson.Default);
        Assert.NotNull(output);
        Assert.False(string.IsNullOrWhiteSpace(output.Snapshot));
        var page = await Invoke<ReadSnapshotRequest, ReadSnapshotGrpcResponse>(channel, SnapshotService, "ReadSnapshot",
            new() { CanonicalName = output.Snapshot, PageSize = 10 });
        Assert.Equal(new long?[] { 1, 2, 3 }, page.Rows.Select(row => row.Fields["value"].IntValue));
        Assert.Null(page.NextPageToken);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task ReadSnapshot_Pages_Persisted_Rows_Through_Grpc() {
        var operation = await Call<SchemataReport, GenerateReportRequest, Operation>(
            "generate", new() { Name = "dsl-records", Persist = true, Sync = true });
        var operationResponse = operation.Response;
        Assert.NotNull(operationResponse);
        var snapshotPayload = operationResponse.Output;
        Assert.NotNull(snapshotPayload);
        var output = JsonSerializer.Deserialize<ReportOperationOutput>(snapshotPayload, SchemataJson.Default);
        Assert.NotNull(output);
        Assert.False(string.IsNullOrWhiteSpace(output.Snapshot));
        var request = new ReadSnapshotRequest { CanonicalName = output.Snapshot, PageSize = 2 };

        var first = await Call<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotGrpcResponse>("read", request);
        Assert.Equal(new long?[] { 1, 2 }, first.Rows.Select(row => row.Fields["value"].IntValue));
        Assert.Equal(FieldType.Int64, Assert.Single(first.Schema).Type);
        Assert.NotNull(first.NextPageToken);
        var last = await Call<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotGrpcResponse>("read",
            new() { CanonicalName = output.Snapshot, PageSize = 2, PageToken = first.NextPageToken });
        Assert.Equal(3L, Assert.Single(last.Rows).Fields["value"].IntValue);
        Assert.Null(last.NextPageToken);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task ReadSnapshot_Uses_Persisted_Schema_To_Preserve_Typed_Values() {
        var operation = await Call<SchemataReport, GenerateReportRequest, Operation>("generate",
            new() { Name = "typed-values", Persist = true, Sync = true });
        Assert.True(operation.Error is null, operation.Error?.Message);
        Assert.NotNull(operation.Response);
        var output = JsonSerializer.Deserialize<ReportOperationOutput>(operation.Response!.Output!, SchemataJson.Default)!;
        using (var scope = _factory.Services.CreateScope()) {
            var header = await scope.ServiceProvider.GetRequiredService<IReportSnapshotStore>().GetAsync(output.Snapshot!);
            var schema = JsonSerializer.Deserialize<FieldDescriptor[]>(header!.Schema!, SchemataJson.Default)!;
            Assert.Equal(FieldType.UInt64, schema.Single(field => field.Name == "unsigned").Type);
            Assert.Equal(FieldType.Decimal, schema.Single(field => field.Name == "precise").Type);
        }
        var page = await Call<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotGrpcResponse>("read",
            new() { CanonicalName = output.Snapshot, PageSize = 1 });
        var values = Assert.Single(page.Rows).Fields;
        Assert.Equal(ulong.MaxValue, ulong.Parse(values["unsigned"].StringValue!, CultureInfo.InvariantCulture));
        Assert.Equal(7922816251426433759354395033.5m, decimal.Parse(values["precise"].StringValue!, CultureInfo.InvariantCulture));
        Assert.True(values["missing"].NullValue);
        Assert.True(values["sequence"].ListValue!.Values[0].NullValue);
        Assert.Equal(values["precise"].StringValue, values["sequence"].ListValue!.Values[1].StringValue);
        Assert.Equal(values["precise"].StringValue, values["map"].StructValue!.Fields["ExactKey"].StringValue);
        Assert.Empty(values["empty_list"].ListValue!.Values);
        Assert.Empty(values["empty_map"].StructValue!.Fields);
        Assert.Equal(TimeSpan.FromHours(5.5), DateTimeOffset.ParseExact(values["offset"].StringValue!, "O", CultureInfo.InvariantCulture).Offset);
        Assert.Equal(FieldType.DateTimeOffset, page.Schema.Single(field => field.Name == "offset").Type);
        Assert.NotNull(page.NextPageToken);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task ReadSnapshot_Completes_Computed_Expression_Types_Like_Direct_Insight() {
        QueryInsightResponse direct;
        using (var directScope = _factory.Services.CreateScope()) {
            direct = await directScope.ServiceProvider.GetRequiredService<Schemata.Insight.Skeleton.IInsightService>().QueryAsync(new() {
                Sources = [new() { Alias = "record", Name = "source-records" }],
                Selections = [
                    new() { Alias = "number", Expression = new() { Source = "1.25", Language = "cel" } },
                    new() { Alias = "unsigned", Expression = new() { Source = "18446744073709551615u", Language = "cel" } },
                    new() { Alias = "bytes", Expression = new() { Source = "b'\\000\\xff'", Language = "cel" } },
                ],
            }, null);
        }
        var expected = Schemata.Transport.Grpc.DynamicValueMapper.ToValue(direct.Rows[0]["number"], InsightValueModel.Unsupported);
        var operation = await Call<SchemataReport, GenerateReportRequest, Operation>("generate",
            new() { Name = "computed-values", Persist = true, Sync = true });
        Assert.True(operation.Error is null, operation.Error?.Message);
        var output = JsonSerializer.Deserialize<ReportOperationOutput>(operation.Response!.Output!, SchemataJson.Default)!;
        var page = await Call<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotGrpcResponse>("read",
            new() { CanonicalName = output.Snapshot, PageSize = 1 });
        Assert.Equal(FieldType.Dynamic, page.Schema.Single(field => field.Name == "number").Type);
        var number = Assert.Single(page.Rows).Fields["number"];
        Assert.Equal(1.25, number.NumberValue);
        Assert.Equal(expected.NumberValue, number.NumberValue);
        Assert.Null(number.StringValue);
        var values = Assert.Single(page.Rows).Fields;
        Assert.Equal(FieldType.Dynamic, page.Schema.Single(field => field.Name == "unsigned").Type);
        Assert.Equal("18446744073709551615", values["unsigned"].StringValue);
        Assert.Equal(FieldType.Dynamic, page.Schema.Single(field => field.Name == "bytes").Type);
        Assert.Equal(new byte[] { 0, 255 }, Convert.FromBase64String(values["bytes"].StringValue!));
        Assert.Equal(Schemata.Common.ScalarKind.Double, number.TypeLabel);
        Assert.Equal(Schemata.Common.ScalarKind.UInt64, values["unsigned"].TypeLabel);
        Assert.Equal(Schemata.Common.ScalarKind.Bytes, values["bytes"].TypeLabel);
        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<Schemata.Report.Skeleton.IReportService>();
        var persisted = await service.RunAsync(new() { Name = "dsl-records", Persist = true, Query = new() {
            Sources = [new() { Alias = "record", Name = "source-records" }],
            Transformations = [
                new() { Compute = [new() { Expression = new() { Source = "record.value == 1 ? 1 : '1'", Language = "cel" }, Alias = "key" }] },
                new() { GroupBy = new() { Keys = ["key"], Aggregations = [new() { Field = "*", Function = AggregationFunction.Count, Alias = "count" }] } },
            ], Selections = [new() { Field = "key" }, new() { Field = "count" }],
        } });
        var mixed = await Call<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotGrpcResponse>("read",
            new() { CanonicalName = persisted.Snapshot, PageSize = 10 });
        Assert.Equal(2, mixed.Rows.Count);
        Assert.Equal(FieldType.Dynamic, mixed.Schema.Single(field => field.Name == "key").Type);
        var decoded = ReadSnapshotGrpcResponse.ToResponse(mixed);
        Assert.Contains(decoded.Rows, row => Equals(1L, row["key"]) && Equals(1L, row["count"]));
        Assert.Contains(decoded.Rows, row => Equals("1", row["key"]) && Equals(2L, row["count"]));
        var precision = await service.RunAsync(new() { Name = "typed-values", Persist = true, Query = new() {
            Sources = [new() {
                Alias = "v",
                Name = "typed-values",
            }], Selections = [new() { Alias = "value", Expression = new() {
                Source = "[v.id == 1 ? v.precise : '1', v.unsigned, v.blob, v.timestamp, v.offset, v.identifier, v.duration, v.character, v.flag, v.number, null, [], {}, {'exact':v.precise}]",
                Language = "cel",
            } }],
        } });
        var precisionPage = await Call<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotGrpcResponse>("read",
            new() { CanonicalName = precision.Snapshot, PageSize = 10 });
        var restored = ReadSnapshotGrpcResponse.ToResponse(precisionPage);
        Assert.Equal(3, restored.Rows.Count);
        Assert.Contains(restored.Rows, row => Assert.IsAssignableFrom<System.Collections.Generic.IList<object?>>(row["value"])[0] is decimal);
        Assert.Contains(restored.Rows, row => Equals("1", Assert.IsAssignableFrom<System.Collections.Generic.IList<object?>>(row["value"])[0]));
        Assert.All(restored.Rows, row => {
            var cells = Assert.IsAssignableFrom<System.Collections.Generic.IList<object?>>(row["value"]);
            Assert.Equal(ulong.MaxValue, cells[1]);
            Assert.Equal(new byte[] { 0, 255 }, Assert.IsType<byte[]>(cells[2]));
            Assert.Equal(new DateTime(638999999999999999, DateTimeKind.Utc), cells[3]);
            Assert.Equal(TimeSpan.FromHours(5.5), Assert.IsType<DateTimeOffset>(cells[4]).Offset);
            Assert.Equal(Guid.Parse("3f0bafc4-298d-4521-a302-8d646c81a515"), cells[5]);
            Assert.Equal(TimeSpan.FromTicks(-1234567890123), cells[6]);
            Assert.Equal('λ', cells[7]); Assert.Equal(false, cells[8]); Assert.Equal(1.25d, cells[9]);
            Assert.Null(cells[10]);
            Assert.Empty(Assert.IsAssignableFrom<System.Collections.Generic.IList<object?>>(cells[11]));
            Assert.Empty(Assert.IsAssignableFrom<System.Collections.Generic.IReadOnlyDictionary<string, object?>>(cells[12]));
            Assert.Equal(7922816251426433759354395033.5m,
                Assert.IsAssignableFrom<System.Collections.Generic.IReadOnlyDictionary<string, object?>>(cells[13])["exact"]);
        });
        var childSnapshot = await service.RunAsync(new() { Name = "typed-values", Persist = true, Query = new() {
            Sources = [new() { Alias = "v", Name = "typed-values" }], Selections = [new() { Field = "v.children", Alias = "children",
                Selections = [new() { Field = "children.number" }, new() { Alias = "computed", Expression = new() { Source = "children.amount", Language = "cel" } }],
            }],
        } });
        var childPage = await Call<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotGrpcResponse>("read",
            new() { CanonicalName = childSnapshot.Snapshot, PageSize = 10 });
        Assert.Equal(3, childPage.Rows.Count);
        Assert.All(childPage.Rows, row => {
            var leaf = Assert.Single(row.Fields["children"].ListValue!.Values).StructValue!.Fields["computed"];
            Assert.Equal(Schemata.Common.ScalarKind.Decimal, leaf.TypeLabel);
            Assert.Equal(7922816251426433759354395033.5m, DynamicValueMapper.FromDynamic(leaf));
            var known = Assert.Single(row.Fields["children"].ListValue!.Values).StructValue!.Fields["number"];
            Assert.Equal(7L, known.IntValue);
            Assert.Null(known.TypeLabel);
        });
        var transformed = await service.RunAsync(new() { Name = "typed-values", Persist = true, Query = new() {
            Sources = [new() { Alias = "v", Name = "typed-values" }], Selections = [new() { Field = "v.children", Alias = "children",
                Transformations = [
                    new() { GroupBy = new() { Keys = ["children.number"], Aggregations = [new() { Field = "children.number", Function = AggregationFunction.Sum, Alias = "number" }] } },
                    new() { Filter = new() { Source = "children.number > 0.0", Language = "cel" } },
                    new() { Compute = [new() { Expression = new() { Source = "children.number * 2.0", Language = "cel" }, Alias = "doubled" }] },
                ], Selections = [new() { Field = "children.number" }, new() { Field = "doubled" },
                    new() { Alias = "observed", Expression = new() { Source = "children.number + 1.0", Language = "cel" } }],
            }],
        } });
        var transformedPage = await Call<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotGrpcResponse>("read",
            new() { CanonicalName = transformed.Snapshot, PageSize = 10 });
        Assert.Equal(FieldType.Double, transformedPage.Schema.Single().Children.Single(field => field.Name == "number").Type);
        Assert.Equal(3, transformedPage.Rows.Count);
        Assert.All(transformedPage.Rows, row => {
            var fields = Assert.Single(row.Fields["children"].ListValue!.Values).StructValue!.Fields;
            Assert.Equal(7d, fields["number"].NumberValue);
            Assert.Equal(14d, DynamicValueMapper.FromDynamic(fields["doubled"]));
            Assert.Equal(8d, DynamicValueMapper.FromDynamic(fields["observed"]));
        });
        var collision = await service.RunAsync(new() { Name = "typed-values", Persist = true, Query = new() {
            Sources = [new() { Alias = "v", Name = "typed-values" }], Selections = [new() { Field = "v.children", Alias = "children",
                Transformations = [new() { GroupBy = new() { Keys = ["o.number"], Aggregations = [new() { Field = "o.number", Function = AggregationFunction.Sum, Alias = "o" }] } },
                    new() { Filter = new() { Source = "o.o > 0.0 && o > 0.0", Language = "cel" } }],
                Selections = [new() { Field = "o.o", Alias = "qualified" }, new() { Field = "o", Alias = "bare" },
                    new() { Alias = "expression", Expression = new() { Source = "o", Language = "cel" } }],
            }],
        } });
        var collisionPage = await Call<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotGrpcResponse>("read",
            new() { CanonicalName = collision.Snapshot, PageSize = 10 });
        Assert.Equal(3, collisionPage.Rows.Count);
        Assert.All(collisionPage.Rows, row => {
            var fields = Assert.Single(row.Fields["children"].ListValue!.Values).StructValue!.Fields;
            Assert.Equal(7d, fields["qualified"].NumberValue);
            Assert.Equal(7d, fields["bare"].NumberValue);
            Assert.Equal(7d, DynamicValueMapper.FromDynamic(fields["expression"]));
        });
    }


    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(false, ReportDispatchMode.Default)]
    [InlineData(true, ReportDispatchMode.Default)]
    [InlineData(false, ReportDispatchMode.RabbitMqAfter)]
    [InlineData(true, ReportDispatchMode.RabbitMqAfter)]
    public async Task Joined_Inline_Operations_And_Snapshots_Match_Direct_Insight_Over_Grpc_And_Local_Run(bool empty, ReportDispatchMode mode) {
        var host = new WebAppFactory(mode);
        await host.RunAsync(async ct => {
            var query = JoinedReportQuery.Create(empty);
            var expectedSchema = empty
                ? new[] { ("token", FieldType.Dynamic) }
                : new[] { ("token", FieldType.Dynamic), ("value", FieldType.Int64) };

            using var channel = host.CreateGrpcChannel();
            using (var call = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(cancellationToken: ct), query)) {
                var result = await call.ResponseAsync;
                AssertGrpc(result.Schema, result.Rows);
            }

            using var scope = host.Services.CreateScope();
            var inline = await scope.ServiceProvider.GetRequiredService<IReportService>().RunAsync(new() { Query = query }, ct: ct);
            Assert.Equal(expectedSchema, inline.Response.Schema.OrderBy(field => field.Name).Select(field => (field.Name, field.Type)));
            if (empty) Assert.Empty(inline.Response.Rows);
            else Assert.Equal(ulong.MaxValue, Assert.IsType<ulong>(Assert.Single(inline.Response.Rows)["token"]));

            foreach (var sync in new[] { true, false }) {
                var request = new GenerateReportRequest { Sync = sync, Query = query };
                var grpc = await Call<SchemataReport, GenerateReportRequest, Operation>("generate", request, host, ct);
                if (!sync) {
                    grpc = await Call<SchemataJobExecution, WaitOperationRequest, Operation>("wait",
                        new() { CanonicalName = grpc.CanonicalName ?? grpc.Name, Timeout = TimeSpan.FromSeconds(30) }, host, ct);
                }
                Assert.True(grpc.Done);
                Assert.Null(grpc.Error);
                using var grpcOutput = JsonDocument.Parse(grpc.Response!.Output!);
                AssertJson(grpcOutput.RootElement.GetProperty("response"));
            }

            var persisted = await Call<SchemataReport, GenerateReportRequest, Operation>("generate", new() {
                Name = "dsl-records", Query = query, Persist = true, Sync = true,
            }, host, ct);
            Assert.Null(persisted.Error);
            var snapshot = JsonSerializer.Deserialize<ReportOperationOutput>(persisted.Response!.Output!, SchemataJson.Default)!.Snapshot;
            Assert.NotNull(snapshot);
            var page = await Call<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotGrpcResponse>("read",
                new() { CanonicalName = snapshot }, host, ct);
            AssertGrpc(page.Schema, page.Rows);

            void AssertJson(JsonElement response) {
                var schema = response.GetProperty("schema").Deserialize<FieldDescriptor[]>(SchemataJson.Default)!;
                Assert.Equal(expectedSchema, schema.OrderBy(field => field.Name).Select(field => (field.Name, field.Type)));
                var rows = response.GetProperty("rows").EnumerateArray();
                if (empty) {
                    Assert.Empty(rows);
                    return;
                }
                var row = Assert.Single(rows);
                Assert.Equal(1, row.GetProperty("value").GetInt32());
                var token = row.GetProperty("token");
                Assert.Equal("uint64", token.GetProperty("kind").GetString());
                Assert.Equal(ulong.MaxValue, ScalarPayloadConverter.ReadValue(token));
            }

            void AssertGrpc(System.Collections.Generic.IEnumerable<DynamicFieldDescriptor<FieldType>> schema,
                System.Collections.Generic.IEnumerable<DynamicStruct> rows) {
                Assert.Equal(expectedSchema, schema.OrderBy(field => field.Name).Select(field => (field.Name, field.Type)));
                if (empty) {
                    Assert.Empty(rows);
                    return;
                }
                var row = Assert.Single(rows).Fields;
                Assert.Equal(1L, row["value"].IntValue);
                Assert.Equal(ScalarKind.UInt64, row["token"].TypeLabel);
                Assert.Equal(ulong.MaxValue, DynamicValueMapper.FromDynamic(row["token"]));
            }
        });
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Generate_Applies_Inline_Filter_And_Order_Through_Grpc() {
        var operation = await Call<SchemataReport, GenerateReportRequest, Operation>("generate", new() {
            Sync = true,
            Query = new() {
                Sources = [new() { Alias = "r", Name = "source-records" }],
                Transformations = [new() { Filter = new() { Source = "r.value > 1", Language = "cel" } }, new() { OrderBy = "r.value desc" }],
                Selections = [new() { Field = "r.value" }],
            },
        });

        Assert.True(operation.Error is null, operation.Error?.Message);
        var output = JsonSerializer.Deserialize<ReportOperationOutput>(operation.Response!.Output!, SchemataJson.Default);
        Assert.Equal([3, 2], output!.Response!.Rows.Select(row => Assert.IsType<JsonElement>(row["value"]).GetInt32()));
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Generate_Groups_An_Inline_Query_Without_Keys() {
        var operation = await Call<SchemataReport, GenerateReportRequest, Operation>("generate", new() {
            Sync = true,
            Query = new() {
                Sources = [new() { Alias = "r", Name = "source-records" }],
                Transformations = [new() { GroupBy = new() { Aggregations = [new() { Field = "*", Function = AggregationFunction.Count, Alias = "count" }] } }],
                Selections = [new() { Field = "count" }],
            },
        });

        Assert.True(operation.Error is null, operation.Error?.Message);
        var output = JsonSerializer.Deserialize<ReportOperationOutput>(operation.Response!.Output!, SchemataJson.Default);
        var row = Assert.Single(output!.Response!.Rows);
        Assert.Equal(3, Assert.IsType<JsonElement>(row["count"]).GetInt32());
    }

    [Fact]
    public async Task Generate_With_Name_And_Query_Returns_InvalidArgument() {
        var error = await Assert.ThrowsAsync<RpcException>(() =>
            Call<SchemataReport, GenerateReportRequest, Operation>(
                "generate", new() { Name = "dsl-records", Query = new(), Sync = true }));

        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Fact]
    public async Task Snapshot_Headers_Are_Read_Only_And_Chunks_Have_No_Resource_Rpc() {
        var operation = await Call<SchemataReport, GenerateReportRequest, Operation>("generate",
            new() { Name = "dsl-records", Persist = true, Sync = true });
        Assert.Null(operation.Error);
        var snapshot = JsonSerializer.Deserialize<ReportOperationOutput>(operation.Response!.Output!, SchemataJson.Default)!.Snapshot;
        Assert.NotNull(snapshot);
        using var channel = _factory.CreateGrpcChannel();
        var header = await Invoke<GetRequest, SchemataReportSnapshot>(channel, SnapshotService, "GetSnapshot", new() { CanonicalName = snapshot });
        Assert.Equal(snapshot, header.CanonicalName);
        Assert.Equal(3, header.RowCount);
        var page = await Invoke<ListRequest, ListResultBase<SchemataReportSnapshot, SchemataReportSnapshot>>(
            channel, SnapshotService, "ListSnapshots", new() { Parent = "reports/dsl-records" });
        Assert.Contains(page.Entities!, row => row.CanonicalName == snapshot);

        await Unavailable<SchemataReportSnapshot, SchemataReportSnapshot>(channel, SnapshotService, "CreateSnapshot", header);
        await Unavailable<SchemataReportSnapshot, SchemataReportSnapshot>(channel, SnapshotService, "UpdateSnapshot", header);
        await Unavailable<DeleteRequest, SchemataReportSnapshot>(channel, SnapshotService, "DeleteSnapshot", new() { CanonicalName = snapshot });
        await Unavailable<GetRequest, SchemataReportSnapshotChunk>(channel, "Schemata.Report.Skeleton.Entities.ChunkService",
            "GetChunk", new() { CanonicalName = snapshot + "/chunks/chunk-0" });
    }

    [Fact]
    public async Task Report_Rpcs_Are_Unimplemented_Without_Report_Transport_Mounts() {
        await using var host = new WebAppFactory("WithoutReportTransports");
        using var channel = host.CreateGrpcChannel();
        await Unavailable<ListRequest, ListResultBase<SchemataReport, SchemataReport>>(channel, ReportService, "ListReports", new());
        await Unavailable<ListRequest, ListResultBase<SchemataReportSnapshot, SchemataReportSnapshot>>(
            channel, SnapshotService, "ListSnapshots", new() { Parent = "reports/dsl-records" });
        await Unavailable<GenerateReportRequest, Operation>(channel, ReportService, "GenerateReport",
            new() { Name = "dsl-records", Persist = true, Sync = true });
        await Unavailable<ReadSnapshotRequest, ReadSnapshotGrpcResponse>(channel, SnapshotService, "ReadSnapshot",
            new() { CanonicalName = "reports/dsl-records/snapshots/daily" });
    }

    private static async Task Unavailable<TRequest, TResponse>(GrpcChannel channel, string service, string method, TRequest request)
        where TRequest : class where TResponse : class {
        var error = await Assert.ThrowsAsync<RpcException>(() => Invoke<TRequest, TResponse>(channel, service, method, request));
        Assert.Equal(StatusCode.Unimplemented, error.StatusCode);
    }

    private async Task<TResponse> Call<TEntity, TRequest, TResponse>(
        string verb, TRequest request, WebAppFactory? host = null, CancellationToken ct = default)
        where TEntity : class
        where TRequest : class
        where TResponse : class {
        var descriptor = ResourceNameDescriptor.ForType<TEntity>();
        using var channel = (host ?? _factory).CreateGrpcChannel();
        return await Invoke<TRequest, TResponse>(channel, GrpcResourceNaming.ServiceFullName(typeof(TEntity)),
            GrpcResourceNaming.CustomMethodName(descriptor, verb), request, ct);
    }

    private static async Task<TResponse> Invoke<TRequest, TResponse>(
        GrpcChannel channel, string service, string name, TRequest request, CancellationToken ct = default)
        where TRequest : class where TResponse : class {
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(TRequest));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(TResponse));
        var method = new Method<TRequest, TResponse>(MethodType.Unary, service, name,
            GrpcMarshallers.Create<TRequest>(model), GrpcMarshallers.Create<TResponse>(model));
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(cancellationToken: ct), request);
        return await call.ResponseAsync;
    }
}
