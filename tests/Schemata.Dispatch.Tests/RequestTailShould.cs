using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Xunit;

namespace Schemata.Dispatch.Tests;

[Trait("Layer", "Unit")]
public class RequestTailShould
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("selected", false)]
    [InlineData("selected", true)]
    public async Task Wraps_The_Selected_Handler_Once_And_Preserves_An_Explicit_Boundary(string? key, bool explicitBoundary) {
        var steps = new List<string>();
        var handler = new Mock<IRequestHandler<Query, string>>(MockBehavior.Strict);
        handler.Setup(h => h.HandleAsync(It.IsAny<Query>(), It.IsAny<AdviceContext>(), CancellationToken.None))
            .ReturnsAsync((Query query, AdviceContext _, CancellationToken _) => {
                steps.Add("handler");
                return query.Value;
            });
        var services = new ServiceCollection();
        if (key is null) {
            services.AddSingleton(handler.Object);
        } else {
            services.AddKeyedSingleton(key, handler.Object);
        }
        services.AddSingleton<RequestHandlerBoundary<Query, string>>((actual, request, context, ct) =>
            WrapAsync("registered", actual, request, context, ct));
        using var provider = services.BuildServiceProvider();
        RequestHandlerBoundary<Query, string>? boundary = explicitBoundary
            ? (actual, request, context, ct) => WrapAsync("explicit", actual, request, context, ct)
            : null;

        var result = await RequestTail.InvokeAsync<Query, string>(new("payload"), key, new(provider), default, boundary);

        var owner = explicitBoundary ? "explicit" : "registered";
        Assert.Equal($"{owner}:payload", result);
        Assert.Equal([$"{owner}:before", "handler", $"{owner}:after"], steps);

        async Task<string> WrapAsync(string name, IRequestHandler<Query, string> actual, Query request,
            AdviceContext context, CancellationToken ct) {
            steps.Add($"{name}:before");
            var result = await actual.HandleAsync(request, context, ct);
            steps.Add($"{name}:after");
            return $"{name}:{result}";
        }
    }

    public sealed record Query(string Value) : IRequest<string>;
}
