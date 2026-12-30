using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Schemata.Insight.Http.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Insight.Http.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class CustomInsightHttpFeatureShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_Uses_The_Catalog_Of_The_Selected_Source_Entity(bool custom) {
        using var factory = new WebAppFactory().WithSourceEntity(custom);
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/v1/insight:query", new {
            sources = new[] { new { alias = "b", name = custom ? "custom_buyers" : "live_buyers" } },
            transformations = new[] { new { order_by = "b.id" } },
            selections = new[] { new { field = "b.full_name" } },
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(new[] { "Ada", "Bob" }, json.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("full_name").GetString()));
    }
}
