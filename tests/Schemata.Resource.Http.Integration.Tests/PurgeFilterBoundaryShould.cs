#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Core.Building;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Expressions.Skeleton;
using Schemata.Resource.Http.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public sealed class PurgeFilterBoundaryShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public PurgeFilterBoundaryShould(WebAppFactory factory) { _factory = factory; }

    [Theory]
    [InlineData("aip", "age >= 18 ; ignored")]
    [InlineData("cel", "age >= 18 ; ignored")]
    [InlineData("aip", "age = 2147483648")]
    [InlineData("aip", "delete_time > timestamp('bad')")]
    [InlineData("aip", "full_name > 'A'")]
    [InlineData("aip", "full_name:'Ada'")]
    [InlineData("cel", "!(age < 18 || full_name.contains('Ada'))")]
    [InlineData("cel", "age / grade > 1")]
    public async Task Reject_Invalid_And_Residual_Filters_Before_Scheduling_Purge(string language, string filter) {
        using var client = _factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/v1/trashes:purge", new PurgeResourceRequest<Trash> {
            Language = language, Filter = filter, Force = true,
        });

        await AssertInvalidFilterAsync(response);
        using var scope = _factory.Services.CreateScope();
        var executions = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
        Assert.False(await executions.AnyAsync(query => query.Where(row => row.Method == "purge")));
    }

    [Theory]
    [InlineData("aip", "age >= 18 ; ignored")]
    [InlineData("cel", "age >= 18 ; ignored")]
    [InlineData("aip", "age = 2147483648")]
    [InlineData("aip", "delete_time > timestamp('bad')")]
    [InlineData("cel", "full_name == '\\uD800'")]
    public async Task Reject_Invalid_Expressions_Before_Querying_List(string language, string rejectedFilter) {
        var observer = new QueryObserver();
        await using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IRepositoryBuildQueryAdvisor<Trash>>(observer)));
        using var client = host.CreateClient();
        var url = $"/v1/trashes?language={language}&filter={Uri.EscapeDataString("age >= 18")}";
        using var accepted = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var calls = observer.Calls;
        Assert.True(calls > 0);

        using var rejected = await client.GetAsync($"/v1/trashes?language={language}&filter={Uri.EscapeDataString(rejectedFilter)}");

        await AssertInvalidFilterAsync(rejected);
        Assert.Equal(calls, observer.Calls);
    }

    [Fact]
    public async Task Strict_List_Rejects_A_Valid_Filter_Without_Equivalent_Translation() {
        await using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Configure<SchemataResourceOptions>(options => options.Expressions.Filtering = FilteringMode.Strict)));
        using var client = host.CreateClient();
        using var supported = await client.GetAsync("/v1/trashes?filter=age%20%3E%3D%2018");
        Assert.Equal(HttpStatusCode.OK, supported.StatusCode);
        using var rejected = await client.GetAsync("/v1/trashes?filter=" + Uri.EscapeDataString("full_name:'Ada'"));
        await AssertInvalidFilterAsync(rejected);
    }

    private static async Task AssertInvalidFilterAsync(HttpResponseMessage response) {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var violation = Assert.Single(body.GetProperty("error").GetProperty("details").EnumerateArray()
            .Where(detail => detail.TryGetProperty("field_violations", out _))
            .SelectMany(detail => detail.GetProperty("field_violations").EnumerateArray()));
        Assert.Equal("filter", violation.GetProperty("field").GetString());
        Assert.Equal(ResourceResources.INVALID_FILTER, violation.GetProperty("reason").GetString());
    }

    private sealed class QueryObserver : IRepositoryBuildQueryAdvisor<Trash>
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, QueryContainer<Trash> query, CancellationToken ct) {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
