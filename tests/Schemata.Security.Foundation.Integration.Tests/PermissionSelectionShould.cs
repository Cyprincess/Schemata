using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Advisors;
using Xunit;

namespace Schemata.Security.Foundation.Integration.Tests;

public sealed class PermissionSelectionShould
{
    [Fact]
    public async Task Keyed_Permission_Only_Replaces_The_Matching_Entity_And_Operation() {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => schema.UseSecurity(options => options.PermissionClaimType = "permission"));
        builder.Services.AddKeyedSingleton<string>((typeof(Tuple), "List"), "inventory.read");
        await using var provider = builder.Services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;

        Assert.Equal("completed", await Invoke(typeof(Tuple), "List", "inventory.read"));
        await Reject(typeof(Tuple), "List", "product.list", "inventory.read");
        await Reject(typeof(Tuple), "List", "tuple.list", "inventory.read");
        Assert.Equal("completed", await Invoke(typeof(Product), "List", "product.list"));
        await Reject(typeof(Product), "List", "inventory.read", "product.list");
        Assert.Equal("completed", await Invoke(typeof(Tuple), "Get", "tuple.get"));
        await Reject(typeof(Tuple), "Get", "inventory.read", "tuple.get");

        Task<string> Invoke(Type entity, string operation, string claim) {
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new("permission", claim)], "test"));
            var advisor = new AuthorizationPipelineAdvisor<Request, string>(
                _ => ResourceTarget.Collection(operation, entity), services.GetRequiredService<IPermissionResolver>(),
                services.GetRequiredService<IPermissionMatcher>(), services);
            return advisor.AdviseAsync(new(services), new(principal), _ => Task.FromResult("completed"), default);
        }

        async Task Reject(Type entity, string operation, string claim, string expectedPermission) {
            var denied = await Assert.ThrowsAsync<PermissionDeniedException>(() => Invoke(entity, operation, claim));
            Assert.NotNull(denied.Details);
            Assert.Contains($"'{expectedPermission}'", Assert.Single(denied.Details.OfType<ResourceInfoDetail>()).Description);
        }
    }

    private sealed class Product;

    private sealed class Request(ClaimsPrincipal principal) : IRequest<string>, IRequestPrincipal
    {
        public ClaimsPrincipal? Principal { get; set; } = principal;
    }
}
