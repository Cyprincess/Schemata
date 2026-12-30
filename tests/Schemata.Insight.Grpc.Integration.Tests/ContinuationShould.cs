using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Grpc.Core;
using Schemata.Insight.Grpc.Integration.Tests.Fixtures;
using Schemata.Insight.Grpc.Wire;
using Schemata.Insight.Skeleton.Queries;
using Xunit;

namespace Schemata.Insight.Grpc.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public sealed class ContinuationShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;
    public ContinuationShould(WebAppFactory factory) => _factory = factory;

    [Fact]
    public async Task Continues_Same_Query_And_Rejects_Changed_Projection() {
        var request = new QueryInsightRequest {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            PageSize = 1,
        };
        var first = await Query(request);
        request.PageToken = first.NextPageToken;
        var second = await Query(request);
        Assert.Single(first.Rows);
        Assert.Single(second.Rows);
        Assert.NotEqual(first.Rows[0].Fields["full_name"].StringValue, second.Rows[0].Fields["full_name"].StringValue);
        Assert.True(string.IsNullOrEmpty(second.NextPageToken));
        request.Selections.Add(new() { Field = "b.full_name" });
        var error = await Assert.ThrowsAsync<RpcException>(() => Query(request));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Fact]
    public async Task Continues_The_Same_Ordered_Query_In_Either_Transport() {
        using var client = _factory.CreateClient();
        var request = new QueryInsightRequest {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            Transformations = [new() { Filter = new() { Source = "id > 0", Language = "cel" } }, new() { OrderBy = "b.id desc, b.full_name" }],
            Selections = [new() { Field = "b.id" }],
            PageSize = 1,
        };

        var first = await Query(request);
        Assert.Equal(2L, Assert.Single(first.Rows).Fields["id"].IntValue);
        using var nextHttp = await ReadPage(first.NextPageToken, 10);
        nextHttp.EnsureSuccessStatusCode();
        var second = await nextHttp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, second.GetProperty("rows")[0].GetProperty("id").GetInt32());

        using var firstHttp = await ReadPage(null);
        firstHttp.EnsureSuccessStatusCode();
        var page = await firstHttp.Content.ReadFromJsonAsync<JsonElement>();
        request.PageToken = page.GetProperty("next_page_token").GetString();
        request.PageSize = 0;
        Assert.Equal(1L, Assert.Single((await Query(request)).Rows).Fields["id"].IntValue);
        request.Transformations[1].OrderBy = "b.id";
        var error = await Assert.ThrowsAsync<RpcException>(() => Query(request));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        using var changed = await ReadPage(first.NextPageToken);
        Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);

        Task<System.Net.Http.HttpResponseMessage> ReadPage(string? token, int size = 1) =>
            client.PostAsJsonAsync("/v1/insight:query", new {
                sources = new[] { new { alias = "b", name = "buyers" } },
                transformations = new object[] {
                    new { filter = new { source = "id > 0", language = "cel" } },
                    new { order_by = request.Transformations[1].OrderBy },
                },
                selections = new[] { new { field = "b.id" } },
                page_size = size, page_token = token,
            });
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("AA")]
    public async Task Rejects_Invalid_Continuation_At_The_Public_Surface(string token) {
        var error = await Assert.ThrowsAsync<RpcException>(() => Query(new() {
            Sources = [new() { Alias = "b", Name = "buyers" }], PageSize = 1, PageToken = token,
        }));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public async Task Reads_Default_And_Oversized_Pages_In_Order(int? size) {
        var response = await Query(new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            Transformations = [new() { OrderBy = "b.id" }],
            PageSize = size,
        });
        Assert.Collection(response.Rows, row => Assert.Equal(1L, row.Fields["id"].IntValue),
            row => Assert.Equal(2L, row.Fields["id"].IntValue));
        Assert.True(string.IsNullOrEmpty(response.NextPageToken));
    }

    [Fact]
    public async Task Rejects_Negative_Page_Size() {
        var error = await Assert.ThrowsAsync<RpcException>(() => Query(new() {
            Sources = [new() { Alias = "b", Name = "buyers" }], PageSize = -1,
        }));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    private async Task<QueryInsightGrpcResponse> Query(QueryInsightRequest request) {
        using var channel = _factory.CreateGrpcChannel();
        var invoker = channel.CreateCallInvoker();
        using var call = invoker.AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), request);
        return await call.ResponseAsync;
    }
}
