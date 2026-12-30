using System;
using Schemata.Insight.Skeleton;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Resource;
using Schemata.Expressions.Skeleton;
using Schemata.Insight.Foundation;
using Schemata.Insight.Foundation.Execution;
using Schemata.Insight.Foundation.Planning;
using Schemata.Insight.Skeleton.Drivers;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton.Queries;
using Xunit;

using Schemata.Abstractions.Advisors;
namespace Schemata.Insight.Foundation.Tests;

/// <summary>
///     The residual scan cap bounds local residual work only; a fully pushed stream pages and counts
///     through the backend contract regardless of cardinality.
/// </summary>
[Trait("Layer", "Unit")]
public sealed class ResidualScanOwnershipShould
{
    [Theory]
    [InlineData(TotalSizeMode.Exact, 12)]
    [InlineData(TotalSizeMode.Estimated, null)]
    [InlineData(TotalSizeMode.None, null)]
    public async Task Custom_Driver_Pages_Beyond_The_Scan_Cap_And_Reports_Only_Its_Total(TotalSizeMode mode, int? expectedTotal) {
        var probe = new Probe { Count = 12 };
        using var provider = Services(probe, applyPage: true);
        var executor = new PlanExecutor(provider, new(provider), Options.Create(new SchemataInsightOptions {
            Expressions = new() { MaxResidualScanRows = 5 },
            TotalSize = mode,
        }));
        var plan = new LimitNode(Source(), 2, 5);
        var request = Request(5);
        request.Skip = 2;

        var first = await executor.ExecuteAsync(plan, request, null, new AdviceContext(provider), default);
        Assert.Equal([2, 3, 4, 5, 6], first.Rows.Select(row => (int)row["value"]!));
        Assert.Equal(expectedTotal, first.TotalSize);
        Assert.NotNull(first.NextPageToken);
        Assert.Equal(6, probe.Read);
        request.PageToken = first.NextPageToken;

        var last = await executor.ExecuteAsync(plan, request, null, new AdviceContext(provider), default);
        Assert.Equal([7, 8, 9, 10, 11], last.Rows.Select(row => (int)row["value"]!));
        Assert.Equal(expectedTotal, last.TotalSize);
        Assert.Null(last.NextPageToken);
        Assert.Equal(11, probe.Read);
        Assert.Collection(probe.Pages,
            page => { Assert.NotNull(page); Assert.Equal((2, 6, mode), (page.Limit.Skip, page.Limit.Take, page.Mode)); },
            page => { Assert.NotNull(page); Assert.Equal((7, 6, mode), (page.Limit.Skip, page.Limit.Take, page.Mode)); });
    }

    [Fact]
    public async Task Custom_Driver_Receives_No_Page_Before_A_Local_Filter() {
        var probe = new Probe { Count = 6 };
        var tree = Mock.Of<IExpressionTree>();
        var compiler = new Mock<IExpressionCompiler>(MockBehavior.Strict);
        Expression<Func<IReadOnlyDictionary<string, object?>, bool>> predicate =
            row => (int)((IReadOnlyDictionary<string, object?>)row["p"]!)["value"]! >= 4;
        compiler.Setup(value => value.Compile<IReadOnlyDictionary<string, object?>, bool>(tree,
            It.IsAny<ExpressionCompileOptions?>())).Returns(predicate);
        using var provider = Services(probe, applyPage: true, compiler: compiler.Object);
        var executor = new PlanExecutor(provider, new(provider), Options.Create(new SchemataInsightOptions {
            Expressions = new() { MaxResidualScanRows = 6 },
        }));
        var filter = new FilterNode(Source(), new(tree, "probe", ExpressionKind.Predicate));
        var selection = new SelectionNode(filter, [new("value", SelectionKind.Field, "p.value", null, [], null)]);
        var plan = new LimitNode(selection, null, 1);
        var request = Request(1);

        var first = await executor.ExecuteAsync(plan, request, null, new AdviceContext(provider), default);
        Assert.Equal(4, Assert.Single(first.Rows)["value"]);
        Assert.Equal(2, first.TotalSize);
        Assert.NotNull(first.NextPageToken);
        request.PageToken = first.NextPageToken;

        var last = await executor.ExecuteAsync(plan, request, null, new AdviceContext(provider), default);
        Assert.Equal(5, Assert.Single(last.Rows)["value"]);
        Assert.Equal(2, last.TotalSize);
        Assert.Null(last.NextPageToken);
        Assert.Equal(2, probe.Pages.Count);
        Assert.All(probe.Pages, Assert.Null);
    }

    [Fact]
    public async Task Pages_Fully_Pushed_Rows_Beyond_The_Scan_Cap_With_An_Exact_Total() {
        var probe = new Probe { Count = 6 };
        using var provider = Services(probe);
        var executor = new PlanExecutor(provider, new(provider), Options.Create(new SchemataInsightOptions {
            Expressions = new() { MaxResidualScanRows = 5 },
        }));

        var response = await executor.ExecuteAsync(new LimitNode(Source(), null, 3), Request(3), null,new AdviceContext(provider),  CancellationToken.None);

        Assert.Equal(Enumerable.Range(0, 3), response.Rows.Select(row => (int)row["value"]!));
        Assert.NotNull(response.NextPageToken);
        Assert.Equal(6, response.TotalSize);
        Assert.Equal(6, probe.Read);
    }

    [Fact]
    public async Task Continues_Fully_Pushed_Later_Pages_Beyond_The_Scan_Cap_Without_Totals() {
        var probe = new Probe { Count = 12 };
        using var provider = Services(probe);
        var executor = new PlanExecutor(provider, new(provider), Options.Create(new SchemataInsightOptions {
            Expressions = new() { MaxResidualScanRows = 5 },
            TotalSize   = Schemata.Abstractions.Resource.TotalSizeMode.None,
        }));

        var seen  = new List<int>();
        string? token = null;
        do {
            var response = await executor.ExecuteAsync(new LimitNode(Source(), null, 5), Request(5, token), null,new AdviceContext(provider),  CancellationToken.None);
            seen.AddRange(response.Rows.Select(row => (int)row["value"]!));
            Assert.Null(response.TotalSize);
            token = response.NextPageToken;
        } while (token is not null);

        Assert.Equal(Enumerable.Range(0, 12), seen);
    }

    [Fact]
    public async Task Rejects_Local_Residual_Work_Beyond_The_Scan_Cap() {
        var probe = new Probe { Count = 6 };
        using var provider = Services(probe);
        var executor = new PlanExecutor(provider, new(provider), Options.Create(new SchemataInsightOptions {
            Expressions = new() { MaxResidualScanRows = 5 },
        }));

        var error = await Assert.ThrowsAsync<InsightValidationException>(async () => {
            var order = new OrderNode(Source(), [new(["value"], false)]);
            await executor.ExecuteAsync(new LimitNode(order, null, 3), Request(3), null, new AdviceContext(provider), CancellationToken.None);
        });

        Assert.Equal(InsightConstants.Reasons.InvalidArgument, error.Reason);
        Assert.Equal("5", error.Metadata!["cap"]);
        Assert.Equal(6, probe.Read);
    }

    private static QueryInsightRequest Request(int pageSize, string? token = null) {
        return new() { Sources = [new() { Alias = "p", Name = "values" }], PageSize = pageSize, PageToken = token };
    }

    private static SourceNode Source() {
        return new("p", new("probe", new Dictionary<string, object?>()));
    }

    private static ServiceProvider Services(Probe probe, bool applyPage = false, IExpressionCompiler? compiler = null) {
        var services = new ServiceCollection();
        ContinuationProtection.Register(services);
        if (compiler is not null) services.AddKeyedSingleton<IExpressionCompiler>("probe", compiler);
        var driver = new Mock<ISourceDriver>(MockBehavior.Strict);
        driver.SetupGet(value => value.Capabilities).Returns(DriverCapabilities.None);
        driver.Setup(value => value.ExecuteAsync(
                       It.IsAny<SubPlan>(), It.IsAny<QueryInsightRequest>(), It.IsAny<ClaimsPrincipal?>(),
                       It.IsAny<CancellationToken>()))
              .Returns((SubPlan plan, QueryInsightRequest _, ClaimsPrincipal? _, CancellationToken ct) => {
                  probe.Pages.Add(plan.Page);
                  var requested = applyPage ? plan.Page : null;
                  var result = new Mock<ISourceResult>(MockBehavior.Strict);
                  result.SetupGet(value => value.Page).Returns(requested is null
                      ? null : new SourcePage(requested.Mode == TotalSizeMode.Estimated ? null : probe.Count));
                  result.SetupGet(value => value.Rows).Returns(probe.Rows(requested?.Limit, ct));
                  result.SetupGet(value => value.Schema).Returns([new("value", FieldType.Int64, "p", false, [])]);
                  result.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
                  return ValueTask.FromResult(result.Object);
              });
        services.AddKeyedSingleton<ISourceDriver>("probe", driver.Object);
        return services.BuildServiceProvider();
    }

    private sealed class Probe
    {
        internal int Count { get; init; } = 6;

        internal int Read { get; private set; }

        internal List<SourcePageRequest?> Pages { get; } = [];

        internal async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Rows(
            LimitNode? limit,
            [EnumeratorCancellation] CancellationToken ct
        ) {
            var values = Enumerable.Range(0, Count);
            if (limit?.Skip is { } skip) values = values.Skip(skip);
            if (limit?.Take is { } take) values = values.Take(take);
            foreach (var value in values) {
                ct.ThrowIfCancellationRequested();
                Read++;
                yield return new Dictionary<string, object?> { ["value"] = value };
                await Task.Yield();
            }
        }
    }
}
