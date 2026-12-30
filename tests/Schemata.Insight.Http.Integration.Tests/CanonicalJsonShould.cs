using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Schemata.Common;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Insight.Http.Integration.Tests.Fixtures;
using Schemata.Insight.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Insight.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class CanonicalJsonShould : IAsyncLifetime
{
    private readonly WebAppFactory factory = new WebAppFactory().WithWireFixtures();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => factory.DisposeAsync().AsTask();

    [Theory]
    [InlineData("{}", false, false)]
    [InlineData("""{"compute":[]}""", false, false)]
    [InlineData("""{"order_by":"b.id desc"}""", true, false)]
    [InlineData("""{"compute":[],"order_by":"b.id desc"}""", true, false)]
    [InlineData("""{"compute":[{"alias":"derived","expression":{"source":"b.id + 10","language":"cel"}}]}""", false, true)]
    [InlineData("""{"compute":[{"alias":"derived","expression":{"source":"b.id + 10","language":"cel"}}],"order_by":"b.id desc"}""", true, true)]
    public async Task Compute_Presence_And_Order_Use_The_Json_Stage_Fields(string json, bool ordered, bool computed) {
        using var http = factory.CreateClient();
        string stages = computed && !ordered ? json + """,{"order_by":"b.id desc"}""" : json;
        using var content = new System.Net.Http.StringContent($$"""
            {"sources":[{"name":"buyers","alias":"b"}],"transformations":[{{stages}}]}
            """, Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("/v1/insight:query", content);

        if (ordered == computed) {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            return;
        }

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var rows = body.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(new[] { 2, 1 }, rows.Select(row => row.GetProperty("id").GetInt32()));

        if (computed) {
            Assert.Equal(new object?[] { 12L, 11L }, rows.Select(row => ScalarPayloadConverter.ReadValue(row.GetProperty("derived"))));
        }
    }

    [Fact]
    public async Task Empty_Group_Produces_One_Empty_Json_Row() {
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/v1/insight:query", new {
            sources = new[] { new { alias = "b", name = "buyers" } },
            transformations = new[] { new { group_by = new { } } },
        });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(Assert.Single(body.GetProperty("rows").EnumerateArray()).EnumerateObject());
    }

    [Fact]
    public async Task Grouped_Map_Keys_Keep_Ordinary_Dotted_Traversal_And_Sorted_Values() {
        using var client = factory.CreateClient();
        using var http = await client.PostAsJsonAsync("/v1/insight:query", new {
            sources = new[] { new { alias = "b", name = "buyers" } }, selections = new object[] { new { field = "b.id", alias = "id" }, new { field = "b.orders", alias = "orders",
                transformations = new object[] { new { group_by = new { keys = new[] { "o.meta" }, aggregations = new object[] { } } },
                    new { order_by = "meta.code asc" } },
                selections = new[] { new { field = "o.meta", alias = "meta" }, new { field = "meta.code", alias = "code" } } } },
        });
        Assert.Equal(HttpStatusCode.OK, http.StatusCode);
        var json = await http.Content.ReadFromJsonAsync<JsonElement>();
        var rows = json.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(new[] { 1, 2 }, rows.Select(row => row.GetProperty("id").GetInt32()).OrderBy(id => id));
        Assert.All(rows, row => {
            Assert.Equal(new object?[] { "A", "Z" }, row.GetProperty("orders").EnumerateArray().Select(child => ScalarPayloadConverter.ReadValue(child.GetProperty("code"))));
            Assert.Equal(new[] { "A", "Z" }, row.GetProperty("orders").EnumerateArray().Select(child => child.GetProperty("meta").GetProperty("code").GetString()));
        });
    }

    [Fact]
    public async Task Group_Output_Named_As_Qualifier_Remains_A_Bare_Scalar_And_Qualified_Field() {
        using var client = factory.CreateClient();
        using var http = await client.PostAsJsonAsync("/v1/insight:query", new {
            sources = new[] { new { alias = "b", name = "buyers" } }, selections = new object[] { new { field = "b.id", alias = "id" }, new { field = "b.orders", alias = "orders",
                transformations = new object[] {
                    new { group_by = new { keys = new[] { "o.status" }, aggregations = new[] { new { field = "o.amount", function = "sum", alias = "o" } } } },
                    new { filter = new { source = "o.o > 0.0 && o > 0.0", language = "cel" } },
                }, selections = new object[] { new { field = "o.o", alias = "qualified" }, new { field = "o", alias = "bare" },
                    new { alias = "expression", expression = new { source = "o", language = "cel" } } } } },
        });
        Assert.Equal(HttpStatusCode.OK, http.StatusCode);
        var json = await http.Content.ReadFromJsonAsync<JsonElement>();
        var rows = json.GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(new[] { 1, 2 }, rows.Select(row => row.GetProperty("id").GetInt32()).OrderBy(id => id));
        Assert.All(rows, row => {
            var child = Assert.Single(row.GetProperty("orders").EnumerateArray());
            Assert.Equal(300d, child.GetProperty("qualified").GetDouble());
            Assert.Equal(300d, child.GetProperty("bare").GetDouble());
            Assert.Equal(300d, ScalarPayloadConverter.ReadValue(child.GetProperty("expression")));
        });
    }

    [Fact]
    public async Task Declared_Source_Alias_Keeps_Its_Public_Bindings() {
        using var client = factory.CreateClient();
        using var http = await client.PostAsJsonAsync("/v1/insight:query", new {
            sources = new[] { new { alias = "full_name", name = "buyers" } }, selections = new object[] {
                new { field = "full_name.id", alias = "id" }, new { alias = "computed", expression = new { source = "full_name.id + 1", language = "cel" } },
            },
        });
        Assert.Equal(HttpStatusCode.OK, http.StatusCode);
        var json = await http.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(new (int, object?)[] { (1, 2L), (2, 3L) }, json.GetProperty("rows").EnumerateArray()
            .OrderBy(row => row.GetProperty("id").GetInt32())
            .Select(row => (row.GetProperty("id").GetInt32(), ScalarPayloadConverter.ReadValue(row.GetProperty("computed")))));
    }

    [Fact]
    public async Task Public_Group_And_Dynamic_Precision_Leaves_Retain_Each_Value_Kind() {
        using var http = factory.CreateClient();
        using var result = await http.PostAsJsonAsync("/v1/insight:query", new {
            sources = new[] { new { alias = "v", name = "values" } },
            transformations = new object[] {
                new { compute = new[] { new { alias = "key", expression = new { source = "v.id == 1 ? 1 : '1'", language = "cel" } } } },
                new { group_by = new { keys = new[] { "key" }, aggregations = new[] { new { field = "*", function = "count", alias = "count" } } } },
            }, selections = new[] { new { field = "key" }, new { field = "count" } },
        });
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        var json = await result.Content.ReadFromJsonAsync<JsonElement>();
        var keys = json.GetProperty("rows").EnumerateArray().Select(row => ScalarPayloadConverter.ReadValue(row.GetProperty("key"))).ToArray();
        Assert.Contains(1L, keys);
        Assert.Contains("1", keys);
        var expected = ValueQuery.From(1);
        foreach (var (name, value) in new (string, object)[] { ("precise", expected.Precise), ("unsigned", expected.Unsigned),
                     ("blob", expected.Blob), ("timestamp", expected.Timestamp), ("offset", expected.Offset), ("identifier", expected.Identifier),
                     ("duration", expected.Duration), ("character", expected.Character), ("flag", expected.Flag), ("number", expected.Number) }) {
            using var projectedHttp = await http.PostAsJsonAsync("/v1/insight:query", new {
                sources = new[] { new { alias = "v", name = "values" } },
                selections = new object[] { new { field = "v.id", alias = "id" }, new { alias = "value", expression = new { source = "v." + name, language = "cel" } } },
            });
            Assert.Equal(HttpStatusCode.OK, projectedHttp.StatusCode);
            var body = await projectedHttp.Content.ReadFromJsonAsync<JsonElement>();
            var restoredHttp = ScalarPayloadConverter.ReadValue(body.GetProperty("rows").EnumerateArray().Single(row => row.GetProperty("id").GetInt32() == 1).GetProperty("value"));
            if (value is byte[] binary) Assert.Equal(binary, Assert.IsType<byte[]>(restoredHttp));
            else Assert.Equal(value, restoredHttp);
        }
    }

    [Fact]
    public async Task Query_RepositoryValues_RoundTrips_Json_Without_Precision_Loss() {
        using var client = factory.CreateClient();
        using var http = await client.PostAsJsonAsync("/v1/insight:query", new { sources = new[] { new { alias = "v", name = "values" } } });
        Assert.Equal(HttpStatusCode.OK, http.StatusCode);
        var json = await http.Content.ReadFromJsonAsync<JsonElement>();
        var expected = ValueQuery.From(1);
        var httpRow = json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("id").GetInt32() == 1);
        Assert.Equal(expected.Unsigned, httpRow.GetProperty("unsigned").GetUInt64());
        Assert.Equal(expected.Precise, httpRow.GetProperty("precise").GetDecimal());
        Assert.Equal(expected.Blob, httpRow.GetProperty("blob").GetBytesFromBase64());
        Assert.Equal(expected.Identifier, httpRow.GetProperty("identifier").GetGuid());
        Assert.Equal(expected.Timestamp, httpRow.GetProperty("timestamp").GetDateTime());
        Assert.Equal(expected.Offset, httpRow.GetProperty("offset").GetDateTimeOffset());
        Assert.Equal(expected.Duration, TimeSpan.Parse(httpRow.GetProperty("duration").GetString()!, CultureInfo.InvariantCulture));
        Assert.Equal("Ready", httpRow.GetProperty("kind").GetString());
        Assert.Equal(long.MinValue, long.Parse(httpRow.GetProperty("signed").GetString()!, CultureInfo.InvariantCulture));
        Assert.Equal(uint.MaxValue, httpRow.GetProperty("positive").GetUInt32());
        Assert.Equal(-1.5f, httpRow.GetProperty("float").GetSingle());
        Assert.Equal(JsonValueKind.Null, httpRow.GetProperty("missing").ValueKind);
        Assert.Equal(expected.Precise, httpRow.GetProperty("amounts").GetProperty("exact")[1].GetDecimal());
        Assert.Equal(expected.Unsigned, httpRow.GetProperty("sequences")[0][1].GetUInt64());
        Assert.Equal(JsonValueKind.Array, httpRow.GetProperty("empty_list").ValueKind);
        Assert.Equal(JsonValueKind.Object, httpRow.GetProperty("empty_map").ValueKind);
    }

    [Theory]
    [InlineData("en-US", "Unknown resource 'missing'.")]
    [InlineData("fr", "Ressource 'missing' inconnue.")]
    public async Task Query_UnknownSource_Preserves_Reason_Metadata_And_Localization(string locale, string localized) {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(locale);
        using var http = await client.PostAsJsonAsync("/v1/insight:query", new { sources = new[] { new { alias = "x", name = "missing" } } });
        Assert.Equal(HttpStatusCode.NotFound, http.StatusCode);
        var json = await http.Content.ReadFromJsonAsync<JsonElement>();
        var error = json.GetProperty("error");
        Assert.Equal("NOT_FOUND", error.GetProperty("status").GetString());
        Assert.Equal("Unknown resource 'missing'.", error.GetProperty("message").GetString());
        var details = error.GetProperty("details").EnumerateArray().ToArray();
        var info = details.Single(d => d.TryGetProperty("reason", out _));
        Assert.Equal("UNKNOWN_SOURCE_NAME", info.GetProperty("reason").GetString());
        Assert.Equal("schemata.insight", info.GetProperty("domain").GetString());
        Assert.Equal("missing", info.GetProperty("metadata").GetProperty("name").GetString());
        Assert.Equal(localized, details.Single(d => d.TryGetProperty("locale", out _)).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Query_DuplicateAlias_Preserves_Invalid_Argument_Reason_And_Arguments() {
        using var client = factory.CreateClient();
        using var http = await client.PostAsJsonAsync("/v1/insight:query", new { sources = new[] {
            new { alias = "v", name = "values" }, new { alias = "v", name = "buyers" },
        } });
        Assert.Equal(HttpStatusCode.BadRequest, http.StatusCode);
        var json = await http.Content.ReadFromJsonAsync<JsonElement>();
        var body = json.GetProperty("error");
        Assert.Equal("INVALID_ARGUMENT", body.GetProperty("status").GetString());
        var info = body.GetProperty("details").EnumerateArray().Single(d => d.TryGetProperty("reason", out _));
        Assert.Equal("INVALID_ARGUMENT", info.GetProperty("reason").GetString());
        Assert.Equal("v", info.GetProperty("metadata").GetProperty("alias").GetString());
        Assert.Equal("Duplicate source alias 'v'.", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Query_Unsupported_Top_Level_Transform_Is_Unimplemented() {
        using var client = factory.CreateClient();
        using var http = await client.PostAsJsonAsync("/v1/insight:query", new { sources = new[] { new { alias = "v", name = "values" } }, transformations = new[] { new { top = 1 } } });
        Assert.Equal(HttpStatusCode.NotImplemented, http.StatusCode);
        var json = await http.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("UNIMPLEMENTED", json.GetProperty("error").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(InsightHttpDispatchMode.Default)]
    [InlineData(InsightHttpDispatchMode.RabbitMqAfter)]
    public async Task Preserves_Json_Precision_When_Dispatch_Is_Local_Or_Remote(InsightHttpDispatchMode mode) {
        var remoteFactory = factory.WithDispatchMode(mode);
        await remoteFactory.RunAsync(async ct => {
            using var client = remoteFactory.CreateClient();
            using var response = await client.PostAsJsonAsync("/v1/insight:query", new { sources = new[] { new { alias = "v", name = "values" } } }, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            var row = json.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("id").GetInt32() == 1);
            var expected = ValueQuery.From(1);
            Assert.Equal(expected.Unsigned, row.GetProperty("unsigned").GetUInt64());
            Assert.Equal(expected.Precise, row.GetProperty("precise").GetDecimal());
            if (remoteFactory.IsRemote) Assert.Single(remoteFactory.Broker!.Requests);
        });
    }
}
