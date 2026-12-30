using System.Linq;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Primitives;
using Moq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Binding;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class OAuthBinderHelpersShould
{
    [Fact]
    public async Task Bind_PreservesWhitespaceOnlyChallenge_ForPkceGrammarRejection() {
        var request = await BindAsync(new() { ["code_challenge"] = "   " });
        using var provider = new ServiceCollection().BuildServiceProvider();

        var opts = new CodeFlowOptions { RequirePkce = false, RequirePkceS256 = true };
        var advisor = new AdviceAuthorizePkce<SchemataApplication>(Options.Create(opts));
        var authz = new AuthorizeContext<SchemataApplication> {
            Application = new() { ClientId = "test" },
            Request     = request,
        };

        var ex = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(new(provider), authz));

        Assert.Equal(OAuthErrors.InvalidRequest, ex.Status);
        Assert.Equal(AuthorizationResources.CODE_CHALLENGE_INVALID,
            Assert.Single(ex.Details!.OfType<ErrorInfoDetail>()).Reason);
    }

    [Fact]
    public async Task Bind_The_Complete_Dpop_Parameter_Name() {
        var request = await BindAsync(new() {
            ["client_id"] = "client-1", ["response_type"] = "code", ["dpop_jkt"] = "thumbprint",
            ["d_pop_jkt"] = "wrong-field",
        });

        Assert.Equal("client-1", request.ClientId);
        Assert.Equal("code", request.ResponseType);
        Assert.Equal("thumbprint", request.DpopJkt);
    }

    [Fact]
    public void Bind_LeavesPropertyDefault_WhenParameterAbsentOrEmpty() {
        var request = new AuthorizeRequest();
        var property = typeof(AuthorizeRequest).GetProperty(nameof(AuthorizeRequest.CodeChallenge));
        Assert.NotNull(property);

        OAuthBinderHelpers.Bind(property, new(), request);
        Assert.Null(request.CodeChallenge);

        OAuthBinderHelpers.Bind(property, new(string.Empty), request);
        Assert.Null(request.CodeChallenge);
    }
    private static async Task<AuthorizeRequest> BindAsync(Dictionary<string, StringValues> values) {
        var http = new DefaultHttpContext { Request = { Query = new QueryCollection(values) } };
        var binding = new Mock<ModelBindingContext>();
        binding.SetupGet(value => value.HttpContext).Returns(http);
        binding.SetupProperty(value => value.Result);
        await new OAuthQueryBinder<AuthorizeRequest>().BindModelAsync(binding.Object);
        return Assert.IsType<AuthorizeRequest>(binding.Object.Result.Model);
    }
}
