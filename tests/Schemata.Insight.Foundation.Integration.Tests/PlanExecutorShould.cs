using System;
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
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Entity.Repository;
using Schemata.Expressions.Aip;
using Schemata.Expressions.Cel;
using Schemata.Expressions.Skeleton;
using Schemata.Insight.Foundation;
using Schemata.Insight.Foundation.Drivers;
using Schemata.Insight.Foundation.Execution;
using Schemata.Insight.Foundation.Planning;
using Schemata.Insight.Skeleton.Drivers;
using Schemata.Insight.Skeleton.Entities;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Insight.Skeleton.Models;
using Schemata.Security.Skeleton;
using Xunit;

using Schemata.Abstractions.Advisors;
namespace Schemata.Insight.Foundation.Integration.Tests;

public class PlanExecutorShould
{
    [Fact]
    public async Task Materialization_Bypasses_Denied_Access_Only_When_Security_Is_Disabled() {
        var access = new Mock<IAccessProvider<SchemataInsightSource, QueryInsightRequest>>();
        access.Setup(provider => provider.HasAccessAsync(
                                     It.IsAny<SchemataInsightSource?>(),
                                     It.IsAny<AccessContext<QueryInsightRequest>>(),
                                     It.IsAny<ClaimsPrincipal?>(),
                                     It.IsAny<CancellationToken>()))
              .ReturnsAsync(AccessDecision.Denied);
        await using var services = CreateRepositoryDriverServices(access);
        var executor = new PlanExecutor(services, new(services), Options.Create(new SchemataInsightOptions()));

        var context = new AdviceContext(services);
        await Assert.ThrowsAsync<PermissionDeniedException>(async () =>
            await executor.MaterializeAsync(RepositorySource(), new(), null, context));

        await using var materialized = await executor.MaterializeAsync(RepositorySource(), new(), null, context, enforceSecurity: false);
        var names = new List<object?>();
        await foreach (var row in materialized.Rows) names.Add(row["name"]);
        Assert.Equal("source", Assert.Single(names));
    }

    [Fact]
    public async Task Creates_And_Disposes_Scoped_Repository_Dependency_Per_Execution() {
        var tracker = new ScopeTracker();
        await using var services = CreateScopeValidatingRepositoryDriverServices(tracker);
        var executor = new PlanExecutor(services, new(services), Options.Create(new SchemataInsightOptions()));

        var response = await executor.ExecuteAsync(RepositorySource(), new(), null, new AdviceContext(services), CancellationToken.None);

        Assert.Single(response.Rows);
        Assert.Equal(1, tracker.Created);
        Assert.Equal(1, tracker.Disposed);

        await using (var materialized = await executor.MaterializeAsync(RepositorySource(), new(), null,new AdviceContext(services),  enforceSecurity: false)) {
            Assert.Equal(1, await CountAsync(materialized.Rows));
            Assert.Equal(2, tracker.Created);
            Assert.Equal(1, tracker.Disposed);
        }

        Assert.Equal(2, tracker.Disposed);
    }

    [Fact]
    public async Task Disposes_Scoped_Repository_Dependency_After_Cancelled_Materialized_Stream() {
        var             tracker      = new ScopeTracker();
        await using var services     = CreateScopeValidatingRepositoryDriverServices(tracker, 2);
        var             executor     = new PlanExecutor(services, new(services), Options.Create(new SchemataInsightOptions()));
        using var       cts          = new CancellationTokenSource();
        var             materialized = await executor.MaterializeAsync(RepositorySource(), new(), null, new AdviceContext(services), enforceSecurity: false, ct: cts.Token);

        try {
            await using var rows = materialized.Rows.GetAsyncEnumerator();
            Assert.True(await rows.MoveNextAsync());
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await rows.MoveNextAsync().AsTask());
        } finally {
            await materialized.DisposeAsync();
        }

        Assert.Equal(1, tracker.Created);
        Assert.Equal(1, tracker.Disposed);
    }

    [Theory]
    [InlineData(TotalSizeMode.None)]
    [InlineData(TotalSizeMode.Exact)]
    public async Task Repository_Pages_At_The_Source_And_Applies_Continuation_Once(TotalSizeMode mode) {
        var tracker = new ScopeTracker();
        await using var services = CreateScopeValidatingRepositoryDriverServices(tracker, rowCount: 9);
        var executor = new PlanExecutor(services, new(services), Options.Create(new SchemataInsightOptions { TotalSize = mode }));
        var plan = new LimitNode(RepositorySource(), 2, 2);
        var request = new QueryInsightRequest { Skip = 2, PageSize = 2 };

        var first = await executor.ExecuteAsync(plan, request, null, new AdviceContext(services), default);
        Assert.Equal(new[] { "source-2", "source-3" }, first.Rows.Select(row => row["name"]));
        Assert.Equal(3, tracker.Read);
        Assert.NotNull(first.NextPageToken);
        request.PageToken = first.NextPageToken;
        var second = await executor.ExecuteAsync(plan, request, null, new AdviceContext(services), default);
        Assert.Equal(new[] { "source-4", "source-5" }, second.Rows.Select(row => row["name"]));
        Assert.Equal(6, tracker.Read);
        Assert.Equal(mode == TotalSizeMode.Exact ? 2 : 0, tracker.Counted);
        Assert.Equal(mode == TotalSizeMode.Exact ? 9 : null, first.TotalSize);
        Assert.Equal(first.TotalSize, second.TotalSize);

        await using var unpaged = await executor.MaterializeAsync(plan, request, null, new AdviceContext(services), enforceSecurity: false);
        Assert.Equal(9, await CountAsync(unpaged.Rows));
        Assert.Equal(mode == TotalSizeMode.Exact ? 2 : 0, tracker.Counted);
    }

    [Theory]
    [InlineData("cel", JoinKind.Inner, "a:x,a:y,b:z")]
    [InlineData("cel", JoinKind.Left, "a:x,a:y,b:z,c:-,d:-,e:-")]
    [InlineData("cel", JoinKind.Right, "a:x,a:y,b:z,-:w,-:v")]
    [InlineData("cel", JoinKind.Full, "a:x,a:y,b:z,c:-,d:-,e:-,-:w,-:v")]
    [InlineData("aip", JoinKind.Full, "a:x,a:y,b:z,c:-,d:-,e:-,-:w,-:v")]
    public async Task Compound_Join_Preserves_Duplicates_Numeric_Null_And_Case_Semantics(string language, JoinKind kind, string expected) {
        IExpressionCompiler compiler = language == "cel" ? new CelCompiler() : new AipCompiler();
        await using var services = new ServiceCollection().AddKeyedSingleton<IExpressionCompiler>(language, compiler).BuildServiceProvider();
        var local = new LocalPipelineExecutor(services);
        var left = RepositorySource() with { SourceSet = ["l"] };
        var right = RepositorySource() with { SourceSet = ["r"] };
        var predicate = language == "cel" ? "l.key == r.key && r.group == l.group" : "l.key = r.key AND r.group = l.group";
        var join = new JoinNode(left, right, kind, new(compiler.Parse(predicate), language, ExpressionKind.Predicate));
        var output = new List<string>();
        await foreach (var row in local.JoinAsync(
                           Rows(Row("l", "a", 7L, "same"), Row("l", "b", null, "same"),
                               Row("l", "c", 7, "Same"), Row("l", "d", 9007199254740993L, "large"),
                               Row("l", "e", 8, null)),
                           Rows(Row("r", "x", 7d, "same"), Row("r", "y", 7U, "same"),
                               Row("r", "z", null, "same"), Row("r", "w", 9007199254740992L, "large"),
                               Row("r", "v", 8, "other")), join, default)) {
            output.Add($"{Label(row, "l")}:{Label(row, "r")}");
        }

        Assert.Equal(expected.Split(','), output);

        static string Label(IReadOnlyDictionary<string, object?> row, string alias) =>
            DynamicValues.Member(row.GetValueOrDefault(alias), "id") is string id ? id : "-";
        static Dictionary<string, object?> Row(string alias, string id, object? key, string? group) =>
            new() { [alias] = new Dictionary<string, object?> { ["id"] = id, ["key"] = key, ["group"] = group } };
        static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Rows(params Dictionary<string, object?>[] rows) {
            foreach (var row in rows) yield return row;
            await Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(JoinKind.Inner)]
    [InlineData(JoinKind.Right)]
    public async Task Compound_Join_Matches_Equal_Decimals_With_Different_Scales_And_Mixed_Numerics(JoinKind kind) {
        var compiler = new AipCompiler();
        await using var services = new ServiceCollection().AddKeyedSingleton<IExpressionCompiler>("aip", compiler).BuildServiceProvider();
        var join = new JoinNode(RepositorySource() with { SourceSet = ["l"] }, RepositorySource() with { SourceSet = ["r"] },
            kind, new(compiler.Parse("l.value = r.value AND l.group = r.group"), "aip", ExpressionKind.Predicate));

        var labels = new List<string>();
        await foreach (var row in new LocalPipelineExecutor(services).JoinAsync(
            Rows("l", (9007199254740993m, "large"), (7, "mixed"), (8m, "mixed")),
            Rows("r", (9007199254740993.0m, "large"), (7m, "mixed"), (8d, "mixed")), join, default)) {
            Assert.True(row.ContainsKey("l"));
            labels.Add(Assert.IsType<string>(DynamicValues.Member(row["r"], "group")));
        }
        Assert.Equal(new[] { "large", "mixed", "mixed" }, labels);

        static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Rows(string alias, params (object Value, string Group)[] values) {
            foreach (var (value, group) in values) {
                yield return new Dictionary<string, object?> { [alias] = new Dictionary<string, object?> {
                    ["value"] = value, ["group"] = group,
                } };
            }
            await Task.CompletedTask;
        }
    }

    private static SourceNode RepositorySource() {
        return new("r", new(RepositoryDriver.DriverName, new Dictionary<string, object?> { ["binding"] = "insightSources" }));
    }

    private static ServiceProvider CreateRepositoryDriverServices(
        Mock<IAccessProvider<SchemataInsightSource, QueryInsightRequest>> access
    ) {
        var repository = new Mock<IRepository<SchemataInsightSource>>();
        repository.Setup(r => r.ListAsync<SchemataInsightSource>(
                              It.IsAny<Func<IQueryable<SchemataInsightSource>, IQueryable<SchemataInsightSource>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataInsightSource>, IQueryable<SchemataInsightSource>> query,
                            CancellationToken                                                         ct, QueryOptions _)
                           => EntityRows(query(new[] { new SchemataInsightSource { Name = "source" } }.AsQueryable()), ct));

        var services = new ServiceCollection();
        services.AddDataProtection();
        new Schemata.Insight.Foundation.SchemataInsightBuilder(new Schemata.Core.SchemataOptions(), services)
            .AddRepositorySource<SchemataInsightSource, SchemataInsightSource>("insightSources", s => s);
        return services
              .AddSingleton(repository.Object)
              .AddSingleton(access.Object)
              .AddKeyedSingleton<ISourceDriver>(RepositoryDriver.DriverName, static (services, _) => new RepositoryDriver(services))
               .BuildServiceProvider();
    }

    private static ServiceProvider CreateScopeValidatingRepositoryDriverServices(ScopeTracker tracker, int rowCount = 1) {
        var repository = new Mock<IRepository<SchemataInsightSource>>();
        repository.Setup(r => r.ListAsync<SchemataInsightSource>(
                              It.IsAny<Func<IQueryable<SchemataInsightSource>, IQueryable<SchemataInsightSource>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataInsightSource>, IQueryable<SchemataInsightSource>> query,
                            CancellationToken                                                         ct, QueryOptions _)
                           => EntityRows(
                               query(Enumerable.Range(0, rowCount)
                                               .Select(value => new SchemataInsightSource { Name = $"source-{value}" })
                                               .AsQueryable()),
                               ct, tracker));

        repository.Setup(value => value.CountAsync<SchemataInsightSource>(
            It.IsAny<Func<IQueryable<SchemataInsightSource>, IQueryable<SchemataInsightSource>>>(),
            It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<SchemataInsightSource>, IQueryable<SchemataInsightSource>> query,
                            CancellationToken _, QueryOptions _) => {
                      tracker.Counted++;
                      return ValueTask.FromResult(query(Enumerable.Range(0, rowCount)
                          .Select(value => new SchemataInsightSource { Name = $"source-{value}" }).AsQueryable()).Count());
                  });

        var registrations = new ServiceCollection();
        registrations.AddDataProtection();
        new Schemata.Insight.Foundation.SchemataInsightBuilder(new Schemata.Core.SchemataOptions(), registrations)
            .AddRepositorySource<SchemataInsightSource, SchemataInsightSource>("insightSources", s => s);
        return registrations
              .AddScoped<IDisposable>(_ => {
                  tracker.Created++;
                  var probe = new Mock<IDisposable>();
                  probe.Setup(disposable => disposable.Dispose()).Callback(() => tracker.Disposed++);
                  return probe.Object;
              })
              .AddTransient<IRepository<SchemataInsightSource>>(services => {
                  _ = services.GetRequiredService<IDisposable>();
                  return repository.Object;
              })
              .AddKeyedSingleton<ISourceDriver>(RepositoryDriver.DriverName, static (services, _) => new RepositoryDriver(services))
              .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async IAsyncEnumerable<SchemataInsightSource> EntityRows(
        IEnumerable<SchemataInsightSource> rows,
        [EnumeratorCancellation] CancellationToken ct,
        ScopeTracker? tracker = null
    ) {
        foreach (var row in rows) {
            ct.ThrowIfCancellationRequested();
            if (tracker is not null) tracker.Read++;
            yield return row;
            await Task.Yield();
        }
    }

    private static async Task<int> CountAsync(IAsyncEnumerable<IReadOnlyDictionary<string, object?>> rows) {
        var count = 0;
        await foreach (var _ in rows) {
            count++;
        }

        return count;
    }

    private sealed class ScopeTracker
    {
        public int Created { get; set; }

        public int Disposed { get; set; }

        public int Read { get; set; }

        public int Counted { get; set; }
    }
}
