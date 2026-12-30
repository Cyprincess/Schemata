using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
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

[Trait("Layer", "Unit")]
public sealed class BoundedContinuationShould
{
    [Theory]
    [InlineData("order")]
    [InlineData("group")]
    [InlineData("estimated")]
    public async Task Stops_And_Disposes_Source_At_Scan_Budget(string stage) {
        var probe = new ScanProbe();
        using var provider = Services(probe, 4);
        var local = new LocalPipelineExecutor(provider);
        var source = Source();
        PlanNode plan = stage == "order" ? new OrderNode(source, [new(["p", "value"], false)])
            : new GroupNode(source, ["p.value"], [new("count", AggregationFunction.Count, "p.value")]);
        var options = new SchemataInsightOptions {
            Expressions = new() { MaxResidualScanRows = 4 },
            TotalSize = stage == "estimated" ? Schemata.Abstractions.Resource.TotalSizeMode.Estimated : Schemata.Abstractions.Resource.TotalSizeMode.Exact,
        };
        var executor = new PlanExecutor(provider, local, Options.Create(options));

        var error = await Assert.ThrowsAsync<InsightValidationException>(async () =>
            await executor.ExecuteAsync(plan, new(), null,new AdviceContext(provider),  CancellationToken.None));

        Assert.Equal("INVALID_ARGUMENT", error.Status);
        Assert.Equal(5, probe.Read);
        Assert.True(probe.Disposed);
    }

    [Theory]
    [InlineData("order")]
    [InlineData("group")]
    public async Task Bounds_Local_Materialization_Before_Allocating_The_Complete_Source(string stage) {
        var probe = new ScanProbe();
        using var provider = Services(probe, 4);
        PlanNode plan = stage == "order" ? new OrderNode(Source(), [new(["value"], false)])
            : new GroupNode(Source(), ["value"], [new("count", AggregationFunction.Count, "value")]);
        var local = new LocalPipelineExecutor(provider);
        var error = await Assert.ThrowsAsync<InsightValidationException>(async () => {
            await foreach (var row in local.RunStagesAsync(probe.Rows(), [plan], CancellationToken.None)) {
                Assert.Fail("An overflowing materialization cannot yield a partial result.");
            }
        });
        Assert.Equal("INVALID_ARGUMENT", error.Status);
        Assert.Equal(5, probe.Read);
        Assert.True(probe.Disposed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task Accepts_Complete_Sources_Through_The_Exact_Budget(int count) {
        var probe = new ScanProbe { Count = count };
        using var provider = Services(probe, 4);
        var executor = new PlanExecutor(provider, new(provider), Options.Create(new SchemataInsightOptions { Expressions = new() { MaxResidualScanRows = 4 } }));
        var response = await executor.ExecuteAsync(Source(), new(), null,new AdviceContext(provider),  CancellationToken.None);
        Assert.Equal(Enumerable.Range(0, count), response.Rows.Select(row => (int)row["value"]!));
        Assert.Equal(count, response.TotalSize);
        Assert.Equal(count, probe.Read);
        Assert.True(probe.Disposed);
    }

    [Fact]
    public async Task Disposes_Raw_Source_When_Cancelled_During_Buffering() {
        using var cancellation = new CancellationTokenSource();
        var probe = new ScanProbe { OnRead = count => { if (count == 2) cancellation.Cancel(); } };
        using var provider = Services(probe, 4);
        var executor = new PlanExecutor(provider, new(provider), Options.Create(new SchemataInsightOptions { Expressions = new() { MaxResidualScanRows = 4 } }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await executor.ExecuteAsync(
            new GroupNode(Source(), ["p.value"], []), new(), null,new AdviceContext(provider),  cancellation.Token));
        Assert.Equal(2, probe.Read);
        Assert.True(probe.Disposed);
    }

    [Fact]
    public async Task Groups_Values_By_Type_And_Structure_Without_Delimiter_Collisions() {
        IReadOnlyDictionary<string, object?>[] rows = [
            Row(null, "x"), Row("\0", "x"), Row(1, "x"), Row("1", "x"),
            Row("a\u001fb", "c"), Row("a", "b\u001fc"),
            Row(new List<object?> { 1, "x" }, null), Row(new List<object?> { 1, "x" }, null),
            Row(new Dictionary<string, object?> { ["a"] = 1, ["b"] = "x" }, null),
            Row(new Dictionary<string, object?> { ["b"] = "x", ["a"] = 1 }, null),
            Row(new byte[] { 1, 2 }, null), Row(new byte[] { 1, 2 }, null),
        ];
        using var provider = new ServiceCollection().BuildServiceProvider();
        var local = new LocalPipelineExecutor(provider);
        var plan = new GroupNode(Source(), ["first", "second"], [new("count", AggregationFunction.Count, "first")]);
        var grouped = new List<IReadOnlyDictionary<string, object?>>();
        await foreach (var row in local.RunStagesAsync(Rows(rows), [plan], CancellationToken.None)) grouped.Add(row);
        Assert.Equal(9, grouped.Count);
        Assert.Equal(new[] { 1, 1, 1, 1, 1, 1, 2, 2, 2 }, grouped.Select(row => (int)row["count"]!));
        Assert.Null(grouped[0]["first"]);
        Assert.Equal("\0", grouped[1]["first"]);
        Assert.IsType<int>(grouped[2]["first"]);
        Assert.IsType<string>(grouped[3]["first"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Groups_Map_Keys_Ordinally_Independent_Of_Lookup_Comparer_And_Input_Order(bool reverse) {
        IReadOnlyDictionary<string, object?>[] maps = [
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["a"] = 1, ["nullable"] = null },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["nullable"] = null, ["a"] = 1 },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["A"] = 1, ["nullable"] = null },
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["nullable"] = null, ["A"] = 1 },
        ];
        if (reverse) Array.Reverse(maps);
        using var provider = new ServiceCollection().BuildServiceProvider();
        var local = new LocalPipelineExecutor(provider);
        var plan = new GroupNode(Source(), ["first"], [new("count", AggregationFunction.Count, "first")]);
        var grouped = new List<IReadOnlyDictionary<string, object?>>();
        await foreach (var row in local.RunStagesAsync(Rows(maps.Select(map => Row(map, null))), [plan], CancellationToken.None)) grouped.Add(row);
        Assert.Equal(2, grouped.Count);
        for (var index = 0; index < grouped.Count; index++) {
            var row = grouped[index];
            Assert.Equal(2, row["count"]);
            var map = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(row["first"]);
            var expected = (index == 0) == reverse ? "A" : "a";
            Assert.Equal(new[] { expected, "nullable" }, map.Keys.OrderBy(key => key, StringComparer.Ordinal));
            Assert.Null(map["nullable"]);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task Rejects_Negative_And_Overflowing_Request_Offsets(int skip) {
        var probe = new ScanProbe();
        using var provider = Services(probe, 20);
        var executor = new PlanExecutor(provider, new(provider), Options.Create(new SchemataInsightOptions()));
        var error = await Assert.ThrowsAsync<InsightValidationException>(async () => await executor.ExecuteAsync(
            new LimitNode(Source(), skip, 2), Request(), null,new AdviceContext(provider),  CancellationToken.None));
        Assert.Equal("INVALID_ARGUMENT", error.Status);
        Assert.Equal(0, probe.Read);
    }

    private static QueryInsightRequest Request() => new() { Sources = [new() { Alias = "p", Name = "values" }], PageSize = 2 };
    private static SourceNode Source() => new("p", new("probe", new Dictionary<string, object?>()));
    private static IReadOnlyDictionary<string, object?> Row(object? first, object? second) => new Dictionary<string, object?> { ["first"] = first, ["second"] = second };

    private static ServiceProvider Services(ScanProbe probe, int cap) {
        var services = new ServiceCollection().AddOptions();
        services.Configure<SchemataInsightOptions>(options => options.Expressions.MaxResidualScanRows = cap);
        var result = new Mock<ISourceResult>();
        result.SetupGet(value => value.Rows).Returns(probe.Rows());
        result.SetupGet(value => value.Schema).Returns([new("value", FieldType.Int64, "p", false, [])]);
        result.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var driver = new Mock<ISourceDriver>();
        driver.SetupGet(value => value.Capabilities).Returns(DriverCapabilities.None);
        driver.Setup(value => value.ExecuteAsync(It.IsAny<SubPlan>(), It.IsAny<QueryInsightRequest>(), It.IsAny<ClaimsPrincipal?>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(result.Object));
        services.AddKeyedSingleton<ISourceDriver>("probe", driver.Object);
        return services.BuildServiceProvider();
    }

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Rows(IEnumerable<IReadOnlyDictionary<string, object?>> rows) {
        foreach (var row in rows) { yield return row; await Task.Yield(); }
    }

    private sealed class ScanProbe
    {
        internal int Count { get; init; } = 20;
        internal int Read { get; private set; }
        internal bool Disposed { get; private set; }
        internal Action<int>? OnRead { get; init; }
        internal async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Rows([EnumeratorCancellation] CancellationToken ct = default) {
            try {
                for (var index = 0; index < Count; index++) {
                    ct.ThrowIfCancellationRequested();
                    Read++;
                    OnRead?.Invoke(Read);
                    yield return new Dictionary<string, object?> { ["value"] = index };
                    await Task.Yield();
                }
            } finally { Disposed = true; }
        }
    }
}
