using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Xunit;

namespace Schemata.Authorization.Foundation.Tests;

public class RichAuthorizationShould
{
    private static IAuthorizationDetailTypeDescriptor Descriptor(string type) {
        var descriptor = new Mock<IAuthorizationDetailTypeDescriptor>();
        descriptor.Setup(d => d.Type).Returns(type);
        return descriptor.Object;
    }

    [Fact]
    public async Task Pass_Through_When_The_Parameter_Is_Absent() {
        var advisor = new AdviceAuthorizeAuthorizationDetails<SchemataApplication>(new AuthorizationDetailsService([]));
        var authz = new AuthorizeContext<SchemataApplication> { Request = new() };

        var result = await advisor.AdviseAsync(new(null!), authz, CancellationToken.None);

        Assert.Equal(AdviseResult.Continue, result);
        Assert.Null(authz.Request.AuthorizationDetails);
    }

    [Fact]
    public async Task Advertise_Registered_Types_In_Discovery() {
        var advisor = new AdviceDiscoveryRichAuthorization([Descriptor("payment_initiation"), Descriptor("account_information")]);
        var discovery = new DiscoveryContext { Issuer = "https://as.example" };

        await advisor.AdviseAsync(new(null!), discovery, CancellationToken.None);

        Assert.NotNull(discovery.Document);
        Assert.Equal(["payment_initiation", "account_information"], discovery.Document!.AuthorizationDetailsTypesSupported);
    }

    [Fact]
    public async Task Omit_The_Discovery_Field_When_No_Descriptor_Is_Registered() {
        var advisor = new AdviceDiscoveryRichAuthorization([]);
        var discovery = new DiscoveryContext { Issuer = "https://as.example" };

        await advisor.AdviseAsync(new(null!), discovery, CancellationToken.None);

        Assert.Null(discovery.Document?.AuthorizationDetailsTypesSupported);
    }
}
