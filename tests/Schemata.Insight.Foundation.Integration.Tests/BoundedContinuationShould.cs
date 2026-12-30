using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Common;
using Schemata.Insight.Foundation;
using Schemata.Insight.Foundation.Execution;
using Schemata.Insight.Foundation.Planning;
using Schemata.Insight.Skeleton.Drivers;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Xunit;

using Schemata.Abstractions.Advisors;
namespace Schemata.Insight.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class BoundedContinuationShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task Continues_After_Fresh_Provider_Restart_With_The_Same_Keyring(bool tenancy) {
        var directory = Directory.CreateTempSubdirectory("schemata-insight-pages-");
        try {
            var tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
            string? token = null;
            var actual = new List<int>();
            do {
                await using var scope = await ScopeAsync(new() { Count = 7 }, 20, directory, tenancy ? tenant : null);
                var executor = new PlanExecutor(scope.Services, new(scope.Services), Options.Create(new SchemataInsightOptions()));
                var request = Request(token);
                var response = await executor.ExecuteAsync(new LimitNode(Source(), 0, 2), request, Principal("alice"),new AdviceContext(scope.Services),  CancellationToken.None);
                actual.AddRange(response.Rows.Select(row => (int)row["value"]!));
                token = response.NextPageToken;
            } while (token is not null);
            Assert.Equal(Enumerable.Range(0, 7), actual);
        } finally { directory.Delete(true); }
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData("source")]
    [InlineData("selection")]
    [InlineData("language")]
    [InlineData("transformation")]
    [InlineData("skip")]
    [InlineData("subject")]
    [InlineData("tenant")]
    [InlineData("tamper")]
    [InlineData("truncate")]
    [InlineData("keyring")]
    public async Task Rejects_Tokens_Outside_Their_Query_And_Caller_Binding(string change) {
        var directory = Directory.CreateTempSubdirectory("schemata-insight-binding-");
        var other = Directory.CreateTempSubdirectory("schemata-insight-other-");
        try {
            var issuing = Guid.Parse("11111111-1111-1111-1111-111111111111");
            var sibling = Guid.Parse("22222222-2222-2222-2222-222222222222");
            await using var issuer = await ScopeAsync(new() { Count = 7 }, 20, directory, issuing);
            var executor = new PlanExecutor(issuer.Services, new(issuer.Services), Options.Create(new SchemataInsightOptions()));
            var first = await executor.ExecuteAsync(new LimitNode(Source(), 0, 2), Request(), Principal("alice"),new AdviceContext(issuer.Services),  CancellationToken.None);
            var token = first.NextPageToken!;
            var request = Request(token);
            if (change == "source") request.Sources = [new() { Alias = "p", Name = "other" }];
            if (change == "selection") request.Selections = [new() { Field = "p.value" }];
            if (change == "language") request.Language = "other";
            if (change == "transformation") request.Transformations = [new() { OrderBy = "value" }];
            if (change == "skip") request.Skip = 1;
            if (change == "tamper") request.PageToken = (token[0] == 'A' ? "B" : "A") + token[1..];
            if (change == "truncate") request.PageToken = token[..(token.Length / 2)];
            var resumedProbe = new ScanProbe { Count = 7 };
            await using var resumedScope = await ScopeAsync(
                resumedProbe, 20, change == "keyring" ? other : directory, change == "tenant" ? sibling : issuing);
            var resumed = new PlanExecutor(resumedScope.Services, new(resumedScope.Services), Options.Create(new SchemataInsightOptions()));
            var error = await Assert.ThrowsAsync<InsightValidationException>(async () => await resumed.ExecuteAsync(
                new LimitNode(Source(), change == "skip" ? 1 : 0, 2), request,
                Principal(change == "subject" ? "bob" : "alice"), new AdviceContext(issuer.Services), CancellationToken.None));
            Assert.Equal("INVALID_ARGUMENT", error.Status);
            Assert.Equal(0, resumedProbe.Read);
            if (change == "tenant") Assert.IsType<System.Security.Cryptography.CryptographicException>(error.InnerException);
        } finally { directory.Delete(true); other.Delete(true); }
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Resumes_Across_Changed_Page_Size_Without_Duplicates_Or_Skips() {
        var directory = Directory.CreateTempSubdirectory("schemata-insight-resize-");
        try {
            var tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
            await using var issuer = await ScopeAsync(new() { Count = 7 }, 20, directory, tenant);
            var executor = new PlanExecutor(issuer.Services, new(issuer.Services), Options.Create(new SchemataInsightOptions()));
            var first = await executor.ExecuteAsync(new LimitNode(Source(), 0, 2), Request(), Principal("alice"), new AdviceContext(issuer.Services), CancellationToken.None);
            var second = await executor.ExecuteAsync(new LimitNode(Source(), 0, 3), Request(first.NextPageToken), Principal("alice"), new AdviceContext(issuer.Services), CancellationToken.None);
            var third = await executor.ExecuteAsync(new LimitNode(Source(), 0, 4), Request(second.NextPageToken), Principal("alice"), new AdviceContext(issuer.Services), CancellationToken.None);

            Assert.Equal([0, 1], first.Rows.Select(row => (int)row["value"]!));
            Assert.Equal([2, 3, 4], second.Rows.Select(row => (int)row["value"]!));
            Assert.Equal([5, 6], third.Rows.Select(row => (int)row["value"]!));
            Assert.Null(third.NextPageToken);
        } finally { directory.Delete(true); }
    }

    [Theory]
    [Trait("Layer", "Integration")]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task Rejects_Protected_Negative_And_Overflowing_Continuation_Offsets(int skip) {
        using var provider = Services(new() { Count = 7 }, 20);
        var request = Request();
        var options = new SchemataInsightOptions();
        var executor = new PlanExecutor(provider, new(provider), Options.Create(options));
        var plan = new LimitNode(Source(), 0, 2);
        var context = new AdviceContext(provider);
        var first = await executor.ExecuteAsync(plan, request, null, context, CancellationToken.None);
        Assert.NotNull(first.NextPageToken);
        var protector = provider.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("Schemata.Insight.Foundation.PageToken");
        var payload = ProtectedContinuation.Decode<JsonObject>(protector, first.NextPageToken);
        request.PageToken = ProtectedContinuation.Encode(protector, payload);
        var control = await executor.ExecuteAsync(plan, request, null, context, CancellationToken.None);
        Assert.Equal([2, 3], control.Rows.Select(row => (int)row["value"]!));

        payload["skip"] = skip;
        request.PageToken = ProtectedContinuation.Encode(protector, payload);
        var error = await Assert.ThrowsAsync<InsightValidationException>(async () =>
            await executor.ExecuteAsync(plan, request, null, context, CancellationToken.None));
        Assert.Equal("INVALID_ARGUMENT", error.Status);
    }

    private static QueryInsightRequest Request(string? token = null) => new() { Sources = [new() { Alias = "p", Name = "values" }], PageSize = 2, PageToken = token };
    private static ClaimsPrincipal Principal(string subject) => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, subject)], "test"));
    private static SourceNode Source() => new("p", new("probe", new Dictionary<string, object?>()));
    private static ServiceProvider Services(ScanProbe probe, int cap, DirectoryInfo? keys = null) {
        var services = new ServiceCollection();
        Compose(services, probe, cap, keys);
        return services.BuildServiceProvider();
    }

    private static async Task<ExecutorScope> ScopeAsync(ScanProbe probe, int cap, DirectoryInfo keys, Guid? tenant) {
        var services = new ServiceCollection();
        if (tenant is not null) {
            var tenants = new ConcurrentDictionary<Guid, SchemataTenant>();
            var manager = new Mock<ITenantManager<SchemataTenant>>();
            manager.Setup(value => value.FindByTenantId(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Returns((Guid identifier, CancellationToken _) => new ValueTask<SchemataTenant?>(
                    tenants.GetOrAdd(identifier, static value => new SchemataTenant { Uid = value, Timestamp = Guid.NewGuid(), Name = value.ToString() })));
            services.AddSingleton(manager.Object);
            new SchemataTenancyBuilder<SchemataTenant>(services).UseState(state => state.CookiePrefix = "n.");
        }
        Compose(services, probe, cap, keys);
        var root = services.BuildServiceProvider();
        if (tenant is null) return new(root);
        var tenancy = root.GetRequiredService<IOptions<SchemataTenancyOptions>>();
        var cache = new MemoryCacheTenantProviderCache(tenancy);
        var scopes = new SchemataTenantServiceScopeFactory<SchemataTenant>(
            root, new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, tenancy));
        return new(root, cache, await scopes.CreateAsync(new(tenant)));
    }

    private static void Compose(IServiceCollection services, ScanProbe probe, int cap, DirectoryInfo? keys) {
        var protection = services.AddDataProtection();
        if (keys is not null) protection.PersistKeysToFileSystem(keys).SetApplicationName("InsightContinuationTests");
        services.Configure<SchemataInsightOptions>(options => options.Expressions.MaxResidualScanRows = cap);
        var result = new Mock<ISourceResult>(MockBehavior.Strict);
        result.SetupGet(value => value.Page).Returns((SourcePage?)null);
        result.SetupGet(value => value.Rows).Returns(probe.Rows());
        result.SetupGet(value => value.Schema).Returns([new("value", FieldType.Int64, "p", false, [])]);
        result.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var driver = new Mock<ISourceDriver>();
        driver.SetupGet(value => value.Capabilities).Returns(DriverCapabilities.None);
        driver.Setup(value => value.ExecuteAsync(It.IsAny<SubPlan>(), It.IsAny<QueryInsightRequest>(), It.IsAny<ClaimsPrincipal?>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromResult(result.Object));
        services.AddKeyedSingleton<ISourceDriver>("probe", driver.Object);
    }

    private sealed class ExecutorScope(ServiceProvider root, MemoryCacheTenantProviderCache? cache = null, AsyncServiceScope? scope = null) : IAsyncDisposable
    {
        internal IServiceProvider Services { get; } = scope?.ServiceProvider ?? root;

        public async ValueTask DisposeAsync() {
            if (scope is { } s) await s.DisposeAsync();
            if (cache is not null) await cache.DisposeAsync();
            await root.DisposeAsync();
        }
    }

    private sealed class ScanProbe
    {
        internal int Count { get; init; } = 20;
        internal int Read { get; private set; }
        internal async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Rows([EnumeratorCancellation] CancellationToken ct = default) {
            for (var index = 0; index < Count; index++) {
                ct.ThrowIfCancellationRequested();
                Read++;
                yield return new Dictionary<string, object?> { ["value"] = index };
                await Task.Yield();
            }
        }
    }
}
