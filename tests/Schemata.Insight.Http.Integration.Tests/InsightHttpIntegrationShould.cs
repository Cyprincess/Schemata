using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Insight.Http.Integration.Tests.Fixtures;
using Schemata.Insight.Skeleton.Advisors;
using Schemata.Insight.Skeleton.Catalog;
using Schemata.Insight.Skeleton.Models;
using Xunit;

namespace Schemata.Insight.Http.Integration.Tests;

[Trait("Category", "Integration")]
public class InsightHttpIntegrationShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public InsightHttpIntegrationShould(WebAppFactory factory) { _factory = factory; }

    [Theory]
    [InlineData(false, TestAuthenticationHandler.TestScheme, TestAuthenticationHandler.OtherScheme)]
    [InlineData(true, TestAuthenticationHandler.OtherScheme, TestAuthenticationHandler.TestScheme)]
    public async Task Query_Selects_The_Explicit_Or_Default_Authentication_Scheme(
        bool useDefaultScheme, string acceptedScheme, string rejectedScheme
    ) {
        const string request = """{"sources":[{"alias":"s","name":"students"}]}""";
        ClaimsPrincipal? principal = null;
        using var factory = _factory.WithAuthentication(useDefaultScheme).WithServices(services => {
            services.AddAuthentication(TestAuthenticationHandler.OtherScheme)
                    .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.TestScheme, _ => { })
                    .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.OtherScheme, _ => { });
            services.AddScoped<IInsightSourceAdvisor>(_ => new PrincipalProbeAdvisor(value => principal = value));
        });
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });

        using var unauthenticated = await Query(client, request);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        client.DefaultRequestHeaders.Authorization = new(rejectedScheme);
        using var wrongScheme = await Query(client, request);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongScheme.StatusCode);
        Assert.Null(principal);

        client.DefaultRequestHeaders.Authorization = new(acceptedScheme);
        using var response = await Query(client, request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("insight-test-user", principal?.Identity?.Name);
        Assert.Equal(acceptedScheme, principal?.Identity?.AuthenticationType);
    }

    [Fact]
    public async Task Query_AllStudents_Returns200WithRowsAndTotal() {
        var client = _factory.CreateClient();

        var response = await Query(client, """{"sources":[{"alias":"s","name":"students"}]}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(3, body.GetProperty("rows").GetArrayLength());
        Assert.Equal(3, body.GetProperty("total_size").GetInt32());
    }

    [Fact]
    public async Task Query_FilterOrderAndPage_ProjectsAndPaginates() {
        var client = _factory.CreateClient();

        var request = """
        {
            "sources": [{ "alias": "s", "name": "students" }],
            "transformations": [
                { "filter": { "source": "age > 20" } },
                { "order_by": "s.age desc, s.full_name" }
            ],
            "selections": [{ "field": "s.full_name" }],
            "page_size": 1
        }
        """;

        var response = await Query(client, request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var rows = body.GetProperty("rows");
        Assert.Equal(1, rows.GetArrayLength());
        Assert.Equal("Ada", rows[0].GetProperty("full_name").GetString());
        Assert.Equal(2, body.GetProperty("total_size").GetInt32());
        Assert.Equal(JsonValueKind.String, body.GetProperty("next_page_token").ValueKind);
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"filter":{"source":"age > 20"},"order_by":"age"}""")]
    [InlineData("""{"filter":{"predicate":{"source":"age > 20"}}}""")]
    [InlineData("""{"filter":{}}""")]
    [InlineData("""{"filter":{"source":" "}}""")]
    [InlineData("""{"filter":"age > 20"}""")]
    [InlineData("""{"order_by":{"order_by":"age"}}""")]
    [InlineData("""{"order_by":" "}""")]
    [InlineData("""{"order_by":", ,"}""")]
    [InlineData("""{"order_by":"age down"}""")]
    [InlineData("""{"compute":[]}""")]
    [InlineData("""{"compute":{"fields":[]}}""")]
    [InlineData("""{"compute":[{}]}""")]
    [InlineData("""{"compute":[{"alias":"a"}]}""")]
    [InlineData("""{"compute":[{"alias":" ","expression":{"source":"1","language":"cel"}}]}""")]
    [InlineData("""{"top":-1}""")]
    [InlineData("""{"skip":-1}""")]
    [InlineData("""{"compute":[{"alias":"a","expression":{"source":" "}}]}""")]
    public async Task Query_Rejects_Invalid_Transformation(string operation) {
        using var client = _factory.CreateClient();
        using var response = await Query(client, $$"""
            {"sources":[{"alias":"s","name":"students"}],"transformations":[{{operation}}]}
            """);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData("""{"aggregations":[{"field":"age","alias":"total"}]}""")]
    [InlineData("""{"aggregations":[{"field":"age","function":99,"alias":"total"}]}""")]
    [InlineData("""{"keys":[null],"aggregations":[]}""")]
    [InlineData("""{"keys":[" "],"aggregations":[]}""")]
    [InlineData("""{"keys":[],"aggregations":[null]}""")]
    [InlineData("""{"keys":[],"aggregations":[{"field":"age","function":"sum","alias":" "}]}""")]
    [InlineData("""{"keys":[],"aggregations":[{"field":" ","function":"sum","alias":"total"}]}""")]
    public async Task Query_Rejects_Invalid_Group_Members(string group) {
        using var client = _factory.CreateClient();
        using var response = await Query(client, $$"""
            {"sources":[{"alias":"s","name":"students"}],"transformations":[{"group_by":{{group}} }]}
            """);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("INVALID_ARGUMENT", body.GetProperty("error").GetProperty("status").GetString());
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData("""{"top":-1}""")]
    [InlineData("""{"skip":-1}""")]
    [InlineData("""{"top":1,"skip":0}""")]
    [InlineData("""{"top":{"count":1}}""")]
    [InlineData("""{"skip":{"count":1}}""")]
    public async Task Query_Rejects_Invalid_Nested_Limit(string operation) {
        using var client = _factory.CreateClient();
        using var response = await Query(client, $$"""
            {"sources":[{"alias":"c","name":"customers"}],"selections":[
                {"field":"c.orders","transformations":[{{operation}}],"selections":[{"field":"o.number"}]}
            ]}
            """);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData("""{"top":0}""", new int[] { })]
    [InlineData("""{"skip":0}""", new[] { 4, 3, 1, 2 })]
    [InlineData("""{"skip":1},{"top":2}""", new[] { 3, 1 })]
    [InlineData("""{"top":2},{"skip":1}""", new[] { 3 })]
    public async Task Query_Applies_Nested_Limits_In_Order(string limits, int[] expected) {
        using var client = _factory.CreateClient();
        using var response = await Query(client, $$"""
            {"sources":[{"alias":"c","name":"customers"}],"selections":[
                {"field":"c.orders","transformations":[{"order_by":"o.status desc, o.number desc"},{{limits}}],
                 "selections":[{"field":"o.number"}]}
            ]}
            """);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var orders = Assert.Single(body.GetProperty("rows").EnumerateArray()).GetProperty("orders");
        Assert.Equal(expected, orders.EnumerateArray().Select(order => order.GetProperty("number").GetInt32()));
    }

    [Fact]
    public async Task Query_UnknownSource_Returns404() {
        var client = _factory.CreateClient();

        var response = await Query(client, """{"sources":[{"alias":"x","name":"missing"}]}""");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Query_Rejects_Join_Without_Predicate() {
        using var client = _factory.CreateClient();
        using var response = await Query(client, """
            {
              "sources": [{"alias":"b","name":"buyers"},{"alias":"p","name":"purchases"}],
              "joins": [{"left":"b","right":"p","kind":1}]
            }
            """);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("INVALID_ARGUMENT", body.GetProperty("error").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Query_JoinWithUnknownAlias_Returns400() {
        var client = _factory.CreateClient();

        var request = """
        {
            "sources": [{ "alias": "b", "name": "buyers" }, { "alias": "p", "name": "purchases" }],
            "joins": [{ "left": "b", "right": "x", "kind": 1, "on": { "source": "b.id == p.buyer_id", "language": "cel" } }]
        }
        """;

        var response = await Query(client, request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Query_NestedChildList_ProjectsFilteredOrderedToppedComputedChildren() {
        var client = _factory.CreateClient();

        var request = """
        {
            "sources": [{ "alias": "c", "name": "customers" }],
            "selections": [
                { "field": "c.full_name", "alias": "full_name" },
                {
                    "field": "c.orders",
                    "alias": "recent_paid_orders",
                    "transformations": [
                        { "filter": { "source": "o.status = 'paid'" } },
                        { "order_by": "o.placed desc" },
                        { "top": 2 }
                    ],
                    "selections": [
                        { "field": "o.number", "alias": "number" },
                        { "expression": { "source": "double(o.amount) * 1.1", "language": "cel" }, "alias": "total" }
                    ]
                }
            ]
        }
        """;

        var response = await Query(client, request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        var row    = body.GetProperty("rows")[0];
        Assert.Equal("Ada", row.GetProperty("full_name").GetString());

        var orders = row.GetProperty("recent_paid_orders");
        Assert.Equal(2, orders.GetArrayLength());
        Assert.Equal(3, orders[0].GetProperty("number").GetInt32());
        Assert.Equal(220d, Assert.IsType<double>(Schemata.Common.ScalarPayloadConverter.ReadValue(orders[0].GetProperty("total"))), 6);
        Assert.Equal(1, orders[1].GetProperty("number").GetInt32());
        Assert.Equal(110d, Assert.IsType<double>(Schemata.Common.ScalarPayloadConverter.ReadValue(orders[1].GetProperty("total"))), 6);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Query_TwoSourceJoin_ProjectsBothSidesFiltered() {
        var client = _factory.CreateClient();

        var request = """
        {
            "sources": [
                { "alias": "b", "name": "buyers" },
                { "alias": "p", "name": "purchases" }
            ],
            "joins": [
                { "left": "b", "right": "p", "kind": 1, "on": { "source": "b.id == p.buyer_id", "language": "cel" } }
            ],
            "transformations": [
                { "filter": { "source": "p.status == 'paid'", "language": "cel" } }
            ],
            "selections": [
                { "field": "b.full_name", "alias": "full_name" },
                { "field": "p.amount", "alias": "amount" }
            ]
        }
        """;

        var response = await Query(client, request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var rows = body.GetProperty("rows");

        Assert.Equal(2, rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray()) {
            Assert.False(string.IsNullOrEmpty(Assert.IsType<string>(Schemata.Common.ScalarPayloadConverter.ReadValue(row.GetProperty("full_name")))));
            Assert.True(Assert.IsType<long>(Schemata.Common.ScalarPayloadConverter.ReadValue(row.GetProperty("amount"))) > 0);
        }
        Assert.Contains(rows.EnumerateArray(), r => Equals("Bob", Schemata.Common.ScalarPayloadConverter.ReadValue(r.GetProperty("full_name")))
            && Equals(200L, Schemata.Common.ScalarPayloadConverter.ReadValue(r.GetProperty("amount"))));
    }

    [Fact]
    public async Task Query_RuntimeRegisteredSource_ResolvesThroughTheDatabaseCatalog() {
        var client = _factory.CreateClient();

        var response = await Query(client, """{"sources":[{"alias":"b","name":"live_buyers"}]}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, body.GetProperty("rows").GetArrayLength());
        Assert.Contains(body.GetProperty("rows").EnumerateArray(),
                        r => r.GetProperty("full_name").GetString() == "Ada");
    }

    private sealed class PrincipalProbeAdvisor(Action<ClaimsPrincipal?> probe) : IInsightSourceAdvisor
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext       ctx,
            SourceBinding       binding,
            SourceConfig        config,
            ClaimsPrincipal?    principal,
            System.Threading.CancellationToken ct = default
        ) {
            probe(principal);
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class TestAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory                               logger,
        UrlEncoder                                    encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string TestScheme = "InsightTest";
        public const string OtherScheme = "OtherInsightTest";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (Request.Headers.Authorization != Scheme.Name) {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.Name, "insight-test-user")], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new(principal, Scheme.Name)));
        }
    }

    private static Task<HttpResponseMessage> Query(HttpClient client, string json) {
        return client.PostAsync("/v1/insight:query", new StringContent(json, Encoding.UTF8, "application/json"));
    }
}
