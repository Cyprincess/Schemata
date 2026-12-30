using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Insight.Foundation;
using Schemata.Insight.Skeleton;
using Schemata.Insight.Skeleton.Drivers;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Tests.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Tests.Shared.DomainRequestFixture;

namespace Schemata.Insight.Foundation.Integration.Tests;

public sealed class InsightRequestContractsShould
{
    [Fact]
    public async Task Insight_Preserves_Typed_And_Dynamic_Scalars_Nested_Structures_And_Pagination() {
        using var broker = new BrokerPair(serviceName: "insight-domain", autoForward: true);
        var setupToken   = CancellationToken.None;

        void ConfigureInsight(IServiceCollection services, bool isWorker) {
            services.AddLogging();
            services.Configure<SchemataInsightOptions>(o => o.Sources["rich"] = new("rich-driver", new Dictionary<string, object?>()));
            services.AddKeyedSingleton<ISourceDriver>("rich-driver", new PrecisionSourceDriver(pageRows: 3));
            services.AddSchemataInsight();
            if (isWorker) {
                broker.ConfigureWorker(services);
            } else {
                broker.ConfigureClient(services);
            }
        }

        var clientServices = new ServiceCollection();
        ConfigureInsight(clientServices, isWorker: false);
        var workerServices = new ServiceCollection();
        ConfigureInsight(workerServices, isWorker: true);

        await using var clientRoot = clientServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var workerRoot = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await broker.RunDomainWorkerAsync(workerRoot, setupToken, async ct => {
            // DefaultInsightService is scoped and resolves IRequestDispatcher from the call scope.
            await using var scope = clientRoot.CreateAsyncScope();
            var insight = scope.ServiceProvider.GetRequiredService<IInsightService>();
            var alice   = Caller("alice");

            var page1 = await insight.QueryAsync(new QueryInsightRequest {
                Sources  = [new() { Alias = "r", Name = "rich" }],
                PageSize = 2,
            }, alice, ct);

            Assert.Equal(2, page1.Rows.Count);
            Assert.NotNull(page1.NextPageToken);
            var first = page1.Rows[0];
            Assert.Equal(9007199254740993L, Assert.IsType<long>(first["big_int"]));
            Assert.Equal(18446744073709551615UL, Assert.IsType<ulong>(first["big_uint"]));
            Assert.Equal(12345678901234567890.12345678m, Assert.IsType<decimal>(first["exact_dec"]));
            Assert.Equal(new DateTime(2026, 12, 19, 15, 0, 0, DateTimeKind.Utc), Assert.IsType<DateTime>(first["ts"]));
            Assert.Equal(TimeSpan.FromMinutes(95), Assert.IsType<TimeSpan>(first["dur"]));
            Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, Assert.IsType<byte[]>(first["raw"]));
            Assert.Equal(42.5m, Assert.IsType<decimal>(first["dyn"]));
            var tags = Assert.IsAssignableFrom<IList<object?>>(first["tags"]);
            Assert.Equal(["a", "b"], tags.Cast<string>());
            var nested = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(first["nested"]);
            Assert.Equal(7L, Assert.IsType<long>(nested["count"]));
            Assert.DoesNotContain(first.Values, v => v is JsonElement);

            // Continuation pagination works across the containers.
            var page2 = await insight.QueryAsync(new QueryInsightRequest {
                Sources   = [new() { Alias = "r", Name = "rich" }],
                PageSize  = 2,
                PageToken = page1.NextPageToken,
            }, alice, ct);
            Assert.Equal(9007199254740995L, Assert.IsType<long>(Assert.Single(page2.Rows)["big_int"]));
            Assert.Null(page2.NextPageToken);
            Assert.Equal(2, broker.Requests.Count);
        });
    }
}
