using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Insight.Foundation;
using Schemata.Insight.Skeleton.Drivers;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton.Queries;

namespace Schemata.Insight.Foundation.Integration.Tests;

internal static class PagedSourceFixture
{
    internal static void Register(IServiceCollection services, params int[] values) {
        const string driverName = "probe";
        services.Configure<SchemataInsightOptions>(options =>
            options.Sources["values"] = new(driverName, new Dictionary<string, object?>()));
        var driver = new Mock<ISourceDriver>(MockBehavior.Strict);
        driver.SetupGet(value => value.Capabilities).Returns(DriverCapabilities.None);
        driver.Setup(value => value.ExecuteAsync(It.IsAny<SubPlan>(), It.IsAny<QueryInsightRequest>(),
                It.IsAny<ClaimsPrincipal?>(), It.IsAny<CancellationToken>()))
            .Returns((SubPlan plan, QueryInsightRequest _, ClaimsPrincipal? _, CancellationToken _) => {
                if (plan.Page is not { Limit: { Take: { } take } limit } || !limit.SourceSet.Contains(plan.SourceAlias)) {
                    throw new InvalidOperationException("This source only supports bounded reads for an aliased source.");
                }

                var rows = values.Skip(limit.Skip ?? 0).Take(take);
                var result = new Mock<ISourceResult>(MockBehavior.Strict);
                result.SetupGet(value => value.Rows).Returns(Stream(rows));
                result.SetupGet(value => value.Schema).Returns([new("value", FieldType.Int64, plan.SourceAlias, false, [])]);
                result.SetupGet(value => value.Page).Returns(new SourcePage(values.Length));
                result.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
                return ValueTask.FromResult(result.Object);
            });
        services.AddKeyedSingleton<ISourceDriver>(driverName, driver.Object);
    }

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Stream(IEnumerable<int> values) {
        foreach (var value in values) yield return new Dictionary<string, object?> { ["value"] = value };
        await Task.CompletedTask;
    }
}
