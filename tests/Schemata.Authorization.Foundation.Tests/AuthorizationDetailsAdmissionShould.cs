using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

public class AuthorizationDetailsAdmissionShould
{
    private const string PaymentDetails = """
        [{"type":"payment_initiation","actions":["initiate"],"institutions":["cb"],"instruction":{"type":"instant"}},{"type":"account_information","actions":["list"],"locations":["https://rs.example"]}]

        """;

    [Fact]
    public async Task Reject_An_Unregistered_Type() {
        var advisor = new AdviceAuthorizeAuthorizationDetails<SchemataApplication>(
            new AuthorizationDetailsService([Descriptor("account_information")]));

        var error = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(
            new(Mock.Of<IServiceProvider>()), Context(["payment_initiation", "account_information"])));

        Assert.Equal(OAuthErrors.InvalidAuthorizationDetails, error.Status);
    }

    [Fact]
    public async Task Reject_A_Type_Outside_The_Client_Registered_Set() {
        var advisor = new AdviceAuthorizeAuthorizationDetails<SchemataApplication>(
            new AuthorizationDetailsService([Descriptor("payment_initiation"), Descriptor("account_information")]));

        var error = await Assert.ThrowsAsync<OAuthException>(() => advisor.AdviseAsync(
            new(Mock.Of<IServiceProvider>()), Context(["account_information"])));

        Assert.Equal(OAuthErrors.InvalidRequest, error.Status);
    }

    [Fact]
    public async Task Preserve_Registered_Details_When_The_Client_Declares_No_Type_Restriction() {
        var advisor = new AdviceAuthorizeAuthorizationDetails<SchemataApplication>(
            new AuthorizationDetailsService([Descriptor("payment_initiation"), Descriptor("account_information")]));
        var authz = Context(null);

        var result = await advisor.AdviseAsync(new(Mock.Of<IServiceProvider>()), authz);

        Assert.Equal(AdviseResult.Continue, result);
        var normalized = Assert.IsType<string>(authz.Request!.AuthorizationDetails);
        Assert.NotEqual(PaymentDetails, normalized);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(PaymentDetails), JsonNode.Parse(normalized)));
    }

    private static AuthorizeContext<SchemataApplication> Context(ICollection<string>? clientTypes) {
        return new() {
            Request = new() {
                ClientId             = "client-1",
                RedirectUri          = "https://rp.example/cb",
                ResponseType         = "code",
                AuthorizationDetails = PaymentDetails,
            },
            Application = new() {
                ClientId                  = "client-1",
                AuthorizationDetailsTypes = clientTypes,
            },
        };
    }

    private static IAuthorizationDetailTypeDescriptor Descriptor(string type) {
        var descriptor = new Mock<IAuthorizationDetailTypeDescriptor>();
        descriptor.Setup(d => d.Type).Returns(type);
        descriptor.Setup(d => d.Validate(It.IsAny<JsonElement>())).Returns((string?)null);

        return descriptor.Object;
    }
}
