using System;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Report.Skeleton;
using System.Linq;
using System.Net.Http.Json;
using Schemata.Insight.Skeleton.Models;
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
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;
using Schemata.Scheduling.Skeleton;
using Xunit;

namespace Schemata.Report.Http.Integration.Tests;

public sealed class ReportComputedWireShould(WebAppFactory _factory) : IClassFixture<WebAppFactory>
{
    [Fact]
    public async Task Snapshot_Json_Preserves_Exact_Dynamic_And_Nested_Computed_Values() {
        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<Schemata.Report.Skeleton.IReportService>();
        var precision = await service.RunAsync(new() { Name = "typed-values", Persist = true, Query = new() {
            Sources = [new() {
                Alias = "v",
                Name = "typed-values",
            }], Selections = [new() { Alias = "value", Expression = new() {
                Source = "[v.id == 1 ? v.precise : '1', v.unsigned, v.blob, v.timestamp, v.offset, v.identifier, v.duration, v.character, v.flag, v.number, null, [], {}, {'exact':v.precise}]",
                Language = "cel",
            } }],
        } });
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
        using var childHttp = await client.GetAsync("/v1/" + childSnapshot.Snapshot + ":read?page_size=10");
        Assert.Equal(System.Net.HttpStatusCode.OK, childHttp.StatusCode);
        using var childBody = JsonDocument.Parse(await childHttp.Content.ReadAsStringAsync());
        var children = childBody.RootElement.GetProperty("rows");
        Assert.Equal(3, children.GetArrayLength());
        Assert.All(children.EnumerateArray(), row => {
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
        var collision = await service.RunAsync(new() { Name = "typed-values", Persist = true, Query = new() {
            Sources = [new() { Alias = "v", Name = "typed-values" }], Selections = [new() { Field = "v.children", Alias = "children",
                Transformations = [new() { GroupBy = new() { Keys = ["o.number"], Aggregations = [new() { Field = "o.number", Function = AggregationFunction.Sum, Alias = "o" }] } },
                    new() { Filter = new() { Source = "o.o > 0.0 && o > 0.0", Language = "cel" } }],
                Selections = [new() { Field = "o.o", Alias = "qualified" }, new() { Field = "o", Alias = "bare" },
                    new() { Alias = "expression", Expression = new() { Source = "o", Language = "cel" } }],
            }],
        } });
        using var collisionHttp = await client.GetAsync("/v1/" + collision.Snapshot + ":read?page_size=10");
        Assert.Equal(System.Net.HttpStatusCode.OK, collisionHttp.StatusCode);
        using var collisionJson = JsonDocument.Parse(await collisionHttp.Content.ReadAsStringAsync());
        var collisions = collisionJson.RootElement.GetProperty("rows");
        Assert.Equal(3, collisions.GetArrayLength());
        Assert.All(collisions.EnumerateArray(), row => {
            var fields = row.GetProperty("children")[0];
            Assert.Equal(7d, fields.GetProperty("qualified").GetDouble());
            Assert.Equal(7d, fields.GetProperty("bare").GetDouble());
            Assert.Equal(7d, ScalarPayloadConverter.ReadValue(fields.GetProperty("expression")));
        });
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(false, ReportDispatchMode.Default)]
    [InlineData(true, ReportDispatchMode.Default)]
    [InlineData(false, ReportDispatchMode.RabbitMqAfter)]
    [InlineData(true, ReportDispatchMode.RabbitMqAfter)]
    public async Task Joined_Inline_Operations_And_Snapshots_Match_Direct_Insight_Over_Http(bool empty, ReportDispatchMode mode) {
        var host = new WebAppFactory(mode);
        await host.RunAsync(async ct => {
            var query = JoinedReportQuery.Create(empty);
            var expectedSchema = empty
                ? new[] { ("token", FieldType.Dynamic) }
                : new[] { ("token", FieldType.Dynamic), ("value", FieldType.Int64) };

            using var http = host.CreateClient();
            using (var result = await http.PostAsJsonAsync("/v1/insight:query", query, SchemataJson.Default, ct)) {
                result.EnsureSuccessStatusCode();
                AssertJson(await result.Content.ReadFromJsonAsync<JsonElement>(ct));
            }
            foreach (var sync in new[] { true, false }) {
                var request = new GenerateReportRequest { Sync = sync, Query = query };
                using var response = await http.PostAsJsonAsync("/v1/reports:generate", request, SchemataJson.Default, ct);
                response.EnsureSuccessStatusCode();
                var operation = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                if (!sync) {
                    var name = operation.GetProperty("name").GetString();
                    using var waited = await http.PostAsJsonAsync($"/v1/{name}:wait", new WaitOperationRequest {
                        Timeout = TimeSpan.FromSeconds(30),
                    }, SchemataJson.Default, ct);
                    waited.EnsureSuccessStatusCode();
                    operation = await waited.Content.ReadFromJsonAsync<JsonElement>(ct);
                }
                Assert.True(operation.GetProperty("done").GetBoolean());
                AssertJson(operation.GetProperty("response").GetProperty("output").GetProperty("response"));

            }

            using var channel = host.CreateGrpcChannel();
            var model = RuntimeTypeModel.Create();
            model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(GenerateReportRequest));
            SchemataProtoModelConfigurator.ConfigureType(model, typeof(Operation));
            var generate = new Method<GenerateReportRequest, Operation>(MethodType.Unary,
                "Schemata.Report.Skeleton.Entities.ReportService", "GenerateReport",
                GrpcMarshallers.Create<GenerateReportRequest>(model), GrpcMarshallers.Create<Operation>(model));
            using var persisted = channel.CreateCallInvoker().AsyncUnaryCall(generate, null, new(cancellationToken: ct), new GenerateReportRequest {
                Name = "dsl-records", Query = query, Persist = true, Sync = true,
            });
            var operationResult = await persisted.ResponseAsync;
            Assert.Null(operationResult.Error);
            var output = JsonSerializer.Deserialize<ReportOperationOutput>(operationResult.Response!.Output!, SchemataJson.Default);
            var snapshot = Assert.IsType<string>(output?.Snapshot);
            AssertJson(await http.GetFromJsonAsync<JsonElement>($"/v1/{snapshot}:read", ct));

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

        });
    }
}
