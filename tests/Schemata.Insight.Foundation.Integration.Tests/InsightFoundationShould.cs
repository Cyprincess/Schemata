using System.Collections.Generic;
using System.Linq;
using Schemata.Abstractions.Resource;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Insight.Foundation;
using Schemata.Insight.Skeleton;
using Schemata.Insight.Skeleton.Drivers;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton.Queries;
using Xunit;

namespace Schemata.Insight.Foundation.Integration.Tests;

public sealed class InsightFoundationShould
{
    [Fact]
    public async Task QueryAsync_With_Foundation_Registration_Executes_Federated_Query_With_Caller_Principal() {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(authenticationType: "test"));
        ClaimsPrincipal? receivedPrincipal = null;
        QueryInsightRequest? receivedRequest = null;

        var result = new Mock<ISourceResult>(MockBehavior.Strict);
        result.SetupGet(current => current.Page).Returns((SourcePage?)null);
        result.SetupGet(current => current.Rows).Returns(Rows());
        result.SetupGet(current => current.Schema).Returns([new("value", FieldType.Int64, "source", false, [])]);
        result.Setup(current => current.DisposeAsync()).Returns(ValueTask.CompletedTask);

        var driver = new Mock<ISourceDriver>(MockBehavior.Strict);
        driver.SetupGet(current => current.Capabilities).Returns(DriverCapabilities.None);
        driver.Setup(current => current.ExecuteAsync(
                        It.IsAny<SubPlan>(),
                        It.IsAny<QueryInsightRequest>(),
                        It.IsAny<ClaimsPrincipal?>(),
                        It.IsAny<CancellationToken>()))
              .Returns((SubPlan _, QueryInsightRequest request, ClaimsPrincipal? caller, CancellationToken _) => {
                  receivedRequest   = request;
                  receivedPrincipal = caller;
                  return ValueTask.FromResult(result.Object);
              });

        var services = new ServiceCollection();
        services.Configure<SchemataInsightOptions>(options =>
            options.Sources["orders"] = new("probe", new Dictionary<string, object?>()));
        services.AddKeyedSingleton<ISourceDriver>("probe", driver.Object);
        services.AddSchemataInsight();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        var insight = scope.ServiceProvider.GetRequiredService<IInsightService>();
        var response = await insight.QueryAsync(new() { Sources = [new() { Alias = "source", Name = "orders" }] }, principal);

        Assert.Equal(42, Assert.Single(response.Rows)["value"]);
        Assert.Same(principal, receivedPrincipal);
        Assert.Same(principal, receivedRequest?.Principal);
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(TotalSizeMode.Exact, 12)]
    [InlineData(TotalSizeMode.None, null)]
    public async Task Unprojected_Query_Can_Read_And_Continue_A_Page_Only_Source(TotalSizeMode mode, int? total) {
        var services = new ServiceCollection().AddSchemataInsight();
        PagedSourceFixture.Register(services, Enumerable.Range(0, 12).ToArray());
        services.Configure<SchemataInsightOptions>(options => {
            options.Expressions.MaxResidualScanRows = 5;
            options.TotalSize = mode;
        });
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var insight = scope.ServiceProvider.GetRequiredService<IInsightService>();
        var request = new QueryInsightRequest { Sources = [new() { Alias = "v", Name = "values" }], PageSize = 5, Skip = 2 };

        var first = await insight.QueryAsync(request, null);
        Assert.Equal([2, 3, 4, 5, 6], first.Rows.Select(row => (int)row["value"]!));
        Assert.Equal(total, first.TotalSize);
        Assert.NotNull(first.NextPageToken);
        request.PageToken = first.NextPageToken;

        var last = await insight.QueryAsync(request, null);
        Assert.Equal([7, 8, 9, 10, 11], last.Rows.Select(row => (int)row["value"]!));
        Assert.Equal(total, last.TotalSize);
        Assert.Null(last.NextPageToken);
    }

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Rows() {
        yield return new Dictionary<string, object?> { ["value"] = 42 };
        await Task.CompletedTask;
    }
}
