using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class AdviceResourceShould
{
    private const string TestClientId = "test-client";
    private const string TestRedirectUri = "https://example.com/callback";
    private const string ResourceA = "https://cal.example.com/";

    #region AdviceAuthorizeResource

    public sealed class Authorize
    {
        private static (AdviceAuthorizeResource<SchemataApplication>, AdviceContext) Create() {
            var sp      = new ServiceCollection().BuildServiceProvider();
            var advisor = new AdviceAuthorizeResource<SchemataApplication>();
            return (advisor, new(sp));
        }

        [Theory]
        [InlineData("https://cal.example.com/")]
        [InlineData("https://cal.example.com/app?q=scim")]
        [InlineData("urn:example:api")]
        [InlineData("foo:bar")]
        public async Task Accept_Well_Formed_Resource_Values(string resource) {
            var (advisor, ctx) = Create();
            var authz = new AuthorizeContext<SchemataApplication> { Request = new() { Resource = [resource] } };

            var result = await advisor.AdviseAsync(ctx, authz);

            Assert.Equal(AdviseResult.Continue, result);
        }

        [Theory]
        [InlineData("cal.example.com")]
        [InlineData("https://cal.example.com/#row")]
        public async Task Reject_Malformed_Resource_Values_With_InvalidTarget(string resource) {
            var (advisor, ctx) = Create();
            var authz = new AuthorizeContext<SchemataApplication> {
                Request = new() {
                    Resource    = [resource],
                    RedirectUri = TestRedirectUri,
                    State       = "xyz",
                },
                ResponseMode = ResponseModes.Query,
            };

            var ex = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(ctx, authz));

            Assert.Equal(OAuthErrors.InvalidTarget, ex.Status);
        }

        [Fact]
        public async Task Pass_Through_When_No_Resource_Is_Requested() {
            var (advisor, ctx) = Create();
            var authz = new AuthorizeContext<SchemataApplication> { Request = new() { ResponseType = "code" } };

            var result = await advisor.AdviseAsync(ctx, authz);

            Assert.Equal(AdviseResult.Continue, result);
        }
    }

    #endregion

    #region AdviceTokenResource

    public sealed class Token
    {
        private static (AdviceTokenResource<SchemataApplication>, AdviceContext) Create() {
            var sp      = new ServiceCollection().BuildServiceProvider();
            var advisor = new AdviceTokenResource<SchemataApplication>();
            return (advisor, new(sp));
        }

        private static TokenRequestContext<SchemataApplication> Context(TokenRequest request) {
            return new() { Request = request, Application = new() { ClientId = TestClientId } };
        }

        [Theory]
        [InlineData("https://cal.example.com/")]
        [InlineData("urn:example:api")]
        [InlineData("foo:bar")]
        public async Task Accept_The_Requested_Resource_For_Grants_Without_Grant_State(string resource) {
            var (advisor, ctx) = Create();
            var request = new TokenRequest {
                GrantType = GrantTypes.ClientCredentials,
                Resource  = [resource],
            };

            var result = await advisor.AdviseAsync(ctx, Context(request));

            Assert.Equal(AdviseResult.Continue, result);
        }

        [Theory]
        [InlineData(GrantTypes.AuthorizationCode)]
        [InlineData(GrantTypes.RefreshToken)]
        public async Task Defer_Grant_Bound_Consistency_To_The_Grant_Handlers(string grantType) {
            var (advisor, ctx) = Create();
            var request = new TokenRequest {
                GrantType = grantType,
                Resource  = [ResourceA],
            };

            var result = await advisor.AdviseAsync(ctx, Context(request));

            Assert.Equal(AdviseResult.Continue, result);
        }

        [Theory]
        [InlineData("https://cal.example.com/#row")]
        [InlineData("cal.example.com")]
        public async Task Reject_Malformed_Resource_Values_With_InvalidTarget(string resource) {
            var (advisor, ctx) = Create();
            var request = new TokenRequest {
                GrantType = GrantTypes.ClientCredentials,
                Resource  = [resource],
            };

            var ex = await Assert.ThrowsAsync<OAuthException>(
                () => advisor.AdviseAsync(ctx, Context(request)));

            Assert.Equal(OAuthErrors.InvalidTarget, ex.Status);
            Assert.Null(ex.RedirectUri);
        }

        [Fact]
        public async Task Pass_Through_When_No_Resource_Is_Requested() {
            var (advisor, ctx) = Create();
            var request = new TokenRequest { GrantType = GrantTypes.ClientCredentials };

            var result = await advisor.AdviseAsync(ctx, Context(request));

            Assert.Equal(AdviseResult.Continue, result);
        }
    }

    #endregion
}
