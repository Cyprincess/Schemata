using System;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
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
using Schemata.Report.Integration.Tests.Fixtures;
using Schemata.Report.Skeleton.Entities;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Transport.Grpc.Wire;
using Xunit;

namespace Schemata.Report.Integration.Tests;

[Trait("Category", "Integration")]
public class ReportGrpcCustomMethodShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public ReportGrpcCustomMethodShould(WebAppFactory factory) { _factory = factory; }

    [Fact]
    public async Task Generate_Uses_Custom_Grpc_Method() {
        var operation = await Call<SchemataReport, GenerateReportRequest, Operation>(
            "generate", new() { Name = "dsl-records", Persist = true, Sync = true });

        Assert.True(operation.Done);
        var response = operation.Response;
        Assert.NotNull(response);
        var payload = response.Output;
        Assert.NotNull(payload);
        var output = JsonSerializer.Deserialize<ReportOperationOutput>(payload, SchemataJson.Default);
        Assert.NotNull(output);
        Assert.False(string.IsNullOrWhiteSpace(output.Snapshot));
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
        using var client = _factory.CreateClient();
        using var http = await client.GetAsync("/v1/" + precision.Snapshot + ":read?page_size=10");
        Assert.Equal(System.Net.HttpStatusCode.OK, http.StatusCode);
        using var body = JsonDocument.Parse(await http.Content.ReadAsStringAsync());
        var httpValues = body.RootElement.GetProperty("rows").EnumerateArray().Select(row =>
            Schemata.Common.ScalarPayloadConverter.ReadValue(row.GetProperty("value"))).ToArray();
        Assert.Equal(3, httpValues.Length);
        Assert.Contains(httpValues, value => Assert.IsAssignableFrom<System.Collections.Generic.IList<object?>>(value)[0] is decimal);
        Assert.All(httpValues, value => Assert.Equal(ulong.MaxValue, Assert.IsAssignableFrom<System.Collections.Generic.IList<object?>>(value)[1]));
        var childSnapshot = await service.RunAsync(new() { Name = "typed-values", Persist = true, Query = new() {
            Sources = [new() { Alias = "v", Name = "typed-values" }], Selections = [new() { Field = "v.children", Alias = "children",
                Selections = [new() { Field = "children.number" }, new() { Alias = "computed", Expression = new() { Source = "children.amount", Language = "cel" } }],
            }],
        } });
        var childPage = await Call<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotGrpcResponse>("read",
            new() { CanonicalName = childSnapshot.Snapshot, PageSize = 10 });
        Assert.All(childPage.Rows, row => {
            var leaf = Assert.Single(row.Fields["children"].ListValue!.Values).StructValue!.Fields["computed"];
            Assert.Equal(Schemata.Common.ScalarKind.Decimal, leaf.TypeLabel);
            Assert.Equal(7922816251426433759354395033.5m, DynamicValueMapper.FromDynamic(leaf));
            var known = Assert.Single(row.Fields["children"].ListValue!.Values).StructValue!.Fields["number"];
            Assert.Equal(7L, known.IntValue);
            Assert.Null(known.TypeLabel);
        });
        using var childHttp = await client.GetAsync("/v1/" + childSnapshot.Snapshot + ":read?page_size=10");
        Assert.Equal(System.Net.HttpStatusCode.OK, childHttp.StatusCode);
        using var childBody = JsonDocument.Parse(await childHttp.Content.ReadAsStringAsync());
        Assert.All(childBody.RootElement.GetProperty("rows").EnumerateArray(), row => {
            var child = row.GetProperty("children")[0];
            Assert.Equal(JsonValueKind.Number, child.GetProperty("number").ValueKind);
            Assert.Equal(7, child.GetProperty("number").GetInt32());
            Assert.Equal(7922816251426433759354395033.5m, ScalarPayloadConverter.ReadValue(child.GetProperty("computed")));
        });
        var localPage = childBody.RootElement.Deserialize<ReadSnapshotResponse>(SchemataJson.Default)!;
        using var roundTrip = JsonDocument.Parse(JsonSerializer.Serialize(localPage, SchemataJson.Default));
        Assert.All(roundTrip.RootElement.GetProperty("rows").EnumerateArray(), row => {
            Assert.Equal(7, row.GetProperty("children")[0].GetProperty("number").GetInt32());
            Assert.Equal(7922816251426433759354395033.5m,
                ScalarPayloadConverter.ReadValue(row.GetProperty("children")[0].GetProperty("computed")));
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
        Assert.All(collisionPage.Rows, row => {
            var fields = Assert.Single(row.Fields["children"].ListValue!.Values).StructValue!.Fields;
            Assert.Equal(7d, fields["qualified"].NumberValue);
            Assert.Equal(7d, fields["bare"].NumberValue);
            Assert.Equal(7d, DynamicValueMapper.FromDynamic(fields["expression"]));
        });
        using var collisionHttp = await client.GetAsync("/v1/" + collision.Snapshot + ":read?page_size=10");
        Assert.Equal(System.Net.HttpStatusCode.OK, collisionHttp.StatusCode);
        using var collisionJson = JsonDocument.Parse(await collisionHttp.Content.ReadAsStringAsync());
        Assert.All(collisionJson.RootElement.GetProperty("rows").EnumerateArray(), row => {
            var fields = row.GetProperty("children")[0];
            Assert.Equal(7d, fields.GetProperty("qualified").GetDouble());
            Assert.Equal(7d, fields.GetProperty("bare").GetDouble());
            Assert.Equal(7d, ScalarPayloadConverter.ReadValue(fields.GetProperty("expression")));
        });
    }


    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Joined_Inline_Operations_And_Snapshots_Match_Direct_Insight_Over_Http_And_Grpc(bool empty) {
        var query = new QueryInsightRequest {
            Sources = [new() { Alias = "l", Name = "source-records" }, new() { Alias = "r", Name = "source-records" }],
            Joins = [new() { Left = "l", Right = "r", Kind = JoinKind.Inner, On = new() { Source = "l.value == r.value", Language = "cel" } }],
            Transformations = [
                new() { Filter = new() { Source = $"l.value == {(empty ? 4 : 1)}", Language = "cel" } },
                new() { Compute = [new() { Alias = "token", Expression = new() { Source = "18446744073709551615u", Language = "cel" } }] },
            ],
        };
        var expectedSchema = empty
            ? new[] { ("token", FieldType.Dynamic) }
            : new[] { ("token", FieldType.Dynamic), ("value", FieldType.Int64) };

        using var http = _factory.CreateClient();
        using var channel = _factory.CreateGrpcChannel();
        using (var result = await http.PostAsJsonAsync("/v1/insight:query", query, SchemataJson.Default)) {
            result.EnsureSuccessStatusCode();
            AssertJson(await result.Content.ReadFromJsonAsync<JsonElement>());
        }
        using (var call = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), query)) {
            var result = await call.ResponseAsync;
            AssertGrpc(result.Schema, result.Rows);
        }

        using var scope = _factory.Services.CreateScope();
        var inline = await scope.ServiceProvider.GetRequiredService<IReportService>().RunAsync(new() { Query = query });
        Assert.Equal(expectedSchema, inline.Response.Schema.OrderBy(field => field.Name).Select(field => (field.Name, field.Type)));
        if (empty) Assert.Empty(inline.Response.Rows);
        else Assert.Equal(ulong.MaxValue, Assert.IsType<ulong>(Assert.Single(inline.Response.Rows)["token"]));

        foreach (var sync in new[] { true, false }) {
            var request = new GenerateReportRequest { Sync = sync, Query = query };
            using var response = await http.PostAsJsonAsync("/v1/reports:generate", request, SchemataJson.Default);
            response.EnsureSuccessStatusCode();
            var operation = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (!sync) {
                var name = operation.GetProperty("name").GetString();
                using var waited = await http.PostAsJsonAsync($"/v1/{name}:wait", new WaitOperationRequest {
                    Timeout = TimeSpan.FromSeconds(30),
                }, SchemataJson.Default);
                waited.EnsureSuccessStatusCode();
                operation = await waited.Content.ReadFromJsonAsync<JsonElement>();
            }
            Assert.True(operation.GetProperty("done").GetBoolean());
            AssertJson(operation.GetProperty("response").GetProperty("output").GetProperty("response"));

            var grpc = await Call<SchemataReport, GenerateReportRequest, Operation>("generate", request);
            if (!sync) {
                grpc = await Call<SchemataJobExecution, WaitOperationRequest, Operation>("wait",
                    new() { CanonicalName = grpc.CanonicalName ?? grpc.Name, Timeout = TimeSpan.FromSeconds(30) });
            }
            Assert.True(grpc.Done);
            Assert.Null(grpc.Error);
            using var grpcOutput = JsonDocument.Parse(grpc.Response!.Output!);
            AssertJson(grpcOutput.RootElement.GetProperty("response"));
        }

        var persisted = await Call<SchemataReport, GenerateReportRequest, Operation>("generate", new() {
            Name = "dsl-records", Query = query, Persist = true, Sync = true,
        });
        Assert.Null(persisted.Error);
        var snapshot = JsonSerializer.Deserialize<ReportOperationOutput>(persisted.Response!.Output!, SchemataJson.Default)!.Snapshot;
        Assert.NotNull(snapshot);
        AssertJson(await http.GetFromJsonAsync<JsonElement>($"/v1/{snapshot}:read"));
        var page = await Call<SchemataReportSnapshot, ReadSnapshotRequest, ReadSnapshotGrpcResponse>("read",
            new() { CanonicalName = snapshot });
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

    private async Task<TResponse> Call<TEntity, TRequest, TResponse>(string verb, TRequest request)
        where TEntity : class
        where TRequest : class
        where TResponse : class {
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(TRequest));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(TResponse));
        var descriptor = ResourceNameDescriptor.ForType<TEntity>();
        var method = new Method<TRequest, TResponse>(
            MethodType.Unary,
            GrpcResourceNaming.ServiceFullName(typeof(TEntity)),
            GrpcResourceNaming.CustomMethodName(descriptor, verb),
            GrpcMarshallers.Create<TRequest>(model),
            GrpcMarshallers.Create<TResponse>(model));
        using var channel = _factory.CreateGrpcChannel();
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(), request);
        return await call.ResponseAsync;
    }
}
