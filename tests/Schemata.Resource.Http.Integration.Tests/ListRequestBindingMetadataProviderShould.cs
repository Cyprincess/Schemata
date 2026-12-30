using System;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Commands;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ListRequestBindingMetadataProviderShould
{
    [Fact]
    public async Task Bind_Derived_List_Request_Properties_From_Snake_Case_Query_Names() {
        using var host = new WebAppFactory();
        using var http = host.CreateClient();
        foreach (var (name, age) in new[] { ("young", 10), ("first", 22), ("second", 20) }) {
            using var created = await http.PostAsJsonAsync("/v1/students", new { full_name = name, age });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        const string route = "/derived-list/age%20%3C%2018/age%20asc/2";
        foreach (var (direction, firstName, lastName) in new[] { ("desc", "first", "second"), ("asc", "second", "first") }) {
            var query = $"?filter=age%20%3E%2018&order_by=age%20{direction}&page_size=1";
            using var first = await http.GetAsync(route + query);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var page = await first.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(firstName, Assert.Single(page.GetProperty("students").EnumerateArray()).GetProperty("full_name").GetString());
            var token = Assert.IsType<string>(page.GetProperty("next_page_token").GetString());

            using var next = await http.GetAsync($"{route}/invalid-token{query}&page_token={Uri.EscapeDataString(token)}");
            Assert.Equal(HttpStatusCode.OK, next.StatusCode);
            var last = await next.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(lastName, Assert.Single(last.GetProperty("students").EnumerateArray()).GetProperty("full_name").GetString());
            Assert.False(last.TryGetProperty("next_page_token", out _));
        }
    }
}

public sealed class DerivedListController(IRequestDispatcher dispatcher) : ControllerBase
{
    [HttpGet("/derived-list/{filter}/{order_by}/{page_size}/{page_token?}")]
    public Task<ListResultBase<Student, Student>> ListAsync(DerivedListRequest request, CancellationToken ct) =>
        dispatcher.SendAsync<ListResourceQueryRequest<Student, Student>, ListResultBase<Student, Student>>(
            new(request, User), ct);

    public sealed class DerivedListRequest : ListRequest;
}
