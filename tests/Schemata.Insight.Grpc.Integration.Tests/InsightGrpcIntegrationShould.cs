using System;
using System.IO;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Insight.Grpc.Integration.Tests.Fixtures;
using Schemata.Insight.Grpc.Wire;
using Schemata.Insight.Skeleton.Advisors;
using Schemata.Insight.Skeleton.Catalog;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Queries;
using Xunit;

namespace Schemata.Insight.Grpc.Integration.Tests;

[Trait("Category", "Integration")]
public class InsightGrpcIntegrationShould : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public InsightGrpcIntegrationShould(WebAppFactory factory) { _factory = factory; }

    [Fact]
    public async Task Query_RejectsIgnoredField_BeforeFilteringOrProjection() {
        var selection = await Assert.ThrowsAsync<RpcException>(() => Query(_factory, new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            Selections = { new() { Field = "b.secret" } },
        }));
        Assert.Equal(StatusCode.InvalidArgument, selection.StatusCode);
        var filter = await Assert.ThrowsAsync<RpcException>(() => Query(_factory, new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            Transformations = [new() { Filter = new() { Source = "has(secret)", Language = "cel" } }],
        }));
        Assert.Equal(StatusCode.InvalidArgument, filter.StatusCode);
        var order = await Assert.ThrowsAsync<RpcException>(() => Query(_factory, new() {
            Sources = [new() { Alias = "secret", Name = "buyers" }],
            Transformations = { new() { OrderBy = "secret" } },
        }));
        Assert.Equal(StatusCode.InvalidArgument, order.StatusCode);
        var rows = await Query(_factory, new() { Sources = [new() { Alias = "b", Name = "buyers" }] });
        Assert.All(rows.Rows, row => Assert.False(row.Fields.ContainsKey("secret")));
    }

    [Fact]
    public async Task Query_ConfiguredScheme_FailsUnauthenticatedWithoutCredentials() {
        using var factory = _factory.WithAuthentication().WithServices(ConfigureAuthentication);

        var ex = await Assert.ThrowsAsync<RpcException>(() => Query(factory, new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
        }));

        Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
    }

    [Fact]
    public async Task Query_ConfiguredScheme_PopulatesPrincipalForAuthenticatedRequest() {
        ClaimsPrincipal? principal = null;
        using var factory = _factory.WithAuthentication().WithServices(services => {
            ConfigureAuthentication(services);
            services.AddScoped<IInsightSourceAdvisor>(_ => new PrincipalProbeAdvisor(value => principal = value));
        });
        var invoker = factory.CreateGrpcChannel().CreateCallInvoker();
        using var call = invoker.AsyncUnaryCall(
            InsightGrpcMethods.Query,
            null,
            new(headers: new() { { "authorization", TestAuthenticationHandler.TestScheme } }),
            new() { Sources = [new() { Alias = "b", Name = "buyers" }], Principal = new(new ClaimsIdentity([new(ClaimTypes.Name, "client")], "client")) });

        var response = await call.ResponseAsync;

        Assert.Equal(2, response.Rows.Count);
        Assert.Equal("insight-test-user", principal?.Identity?.Name);
    }

    [Fact]
    public async Task Query_AllBuyers_ReturnsDynamicRows() {
        var response = await Query(_factory, new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
        });

        Assert.Equal(2, response.Rows.Count);
        Assert.Equal(2, response.TotalSize);
        Assert.Contains(response.Rows, row => row.Fields["full_name"].StringValue == "Ada");
        Assert.Contains(response.Rows, row => row.Fields["full_name"].StringValue == "Bob");
    }

    [Fact]
    public async Task Query_FilteredAndPaged_ProjectsAndPaginates() {
        var response = await Query(_factory, new() {
            Sources         = [new() { Alias = "b", Name = "buyers" }],
            Transformations = [new() { Filter = new() { Source = "id > 1", Language = "cel" } }],
            Selections      = { new() { Field = "b.full_name", Alias = "full_name" } },
            PageSize        = 1,
        });

        Assert.Single(response.Rows);
        Assert.Equal("Bob", response.Rows[0].Fields["full_name"].StringValue);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Query_Rejects_Multiple_Operations_In_One_Stage() {
        var error = await Assert.ThrowsAsync<RpcException>(() => Query(_factory, new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            Transformations = [new() { Filter = new() { Source = "id > 1", Language = "cel" }, OrderBy = "id" }],
        }));

        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Query_Preserves_Explicit_Zero_For_Nested_Limits() {
        var response = await Query(_factory, new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            Selections = {
                new() { Field = "b.orders", Alias = "none", Transformations = [new() { Top = 0 }],
                        Selections = [new() { Field = "o.status" }] },
                new() { Field = "b.orders", Alias = "all", Transformations = [new() { Skip = 0 }],
                        Selections = [new() { Field = "o.status" }] },
            },
        });

        Assert.Equal(2, response.Rows.Count);
        Assert.All(response.Rows, row => {
            Assert.Empty(row.Fields["none"].ListValue!.Values);
            Assert.NotEmpty(row.Fields["all"].ListValue!.Values);
        });
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public void Query_Excludes_The_Caller_From_The_Wire() {
        var request = new QueryInsightRequest { Sources = [new() { Alias = "b", Name = "buyers" }] };
        using var anonymous = new MemoryStream();
        InsightGrpcMethods.Model.Serialize(anonymous, request);
        request.Principal = new(new ClaimsIdentity([new(ClaimTypes.Name, "client")], "client"));
        using var authenticated = new MemoryStream();
        InsightGrpcMethods.Model.Serialize(authenticated, request);

        Assert.Equal(anonymous.ToArray(), authenticated.ToArray());
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Query_Counts_All_Rows_Without_Group_Keys() {
        var response = await Query(_factory, new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            Transformations = [new() {
                GroupBy = new() { Aggregations = [new() { Field = "*", Function = AggregationFunction.Count, Alias = "count" }] },
            }],
            Selections = [new() { Field = "count" }],
        });

        Assert.Equal(2L, Assert.Single(response.Rows).Fields["count"].IntValue);
    }

    [Trait("Layer", "Integration")]
    [Fact]
    public async Task Query_Rejects_An_Empty_Group_Alongside_Another_Operation() {
        var error = await Assert.ThrowsAsync<RpcException>(() => Query(_factory, new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            Transformations = [new() { GroupBy = new(), OrderBy = "b.id" }],
        }));

        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Trait("Layer", "Integration")]
    [Theory]
    [InlineData(AggregationFunction.Unspecified)]
    [InlineData((AggregationFunction)99)]
    public async Task Query_Rejects_Invalid_Aggregation_Even_On_Empty_Input(AggregationFunction function) {
        var error = await Assert.ThrowsAsync<RpcException>(() => Query(_factory, new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            Transformations = [
                new() { Filter = new() { Source = "id < 0", Language = "cel" } },
                new() { GroupBy = new() { Aggregations = [new() { Field = "b.id", Function = function, Alias = "result" }] } },
            ],
        }));

        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Fact]
    public async Task Query_UnknownSource_FailsWithNotFound() {
        var ex = await Assert.ThrowsAsync<RpcException>(() => Query(_factory, new() {
            Sources = [new() { Alias = "x", Name = "missing" }],
        }));

        Assert.Equal(StatusCode.NotFound, ex.StatusCode);
    }

    private static async Task<QueryInsightGrpcResponse> Query(WebAppFactory factory, QueryInsightRequest request) {
        using var channel = factory.CreateGrpcChannel();
        var invoker = channel.CreateCallInvoker();
        using var call = invoker.AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), request);
        return await call.ResponseAsync;
    }

    private static void ConfigureAuthentication(IServiceCollection services) {
        services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.TestScheme, _ => { });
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

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
            if (Request.Headers.Authorization != TestScheme) {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var principal = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.Name, "insight-test-user")], TestScheme));
            return Task.FromResult(AuthenticateResult.Success(new(principal, TestScheme)));
        }
    }
}
