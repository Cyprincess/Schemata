using Schemata.Authorization.Skeleton.Entities;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Skeleton.Tests;

[Trait("Layer", "Unit")]
public sealed class ApplicationConfidentialityShould
{
    [Theory]
    [InlineData(ApplicationTypes.Native, false)]
    [InlineData(ApplicationTypes.Web, true)]
    public void Distinguish_Native_And_Web_Clients_With_The_Same_Password_Method(string applicationType, bool confidential) {
        var application = new SchemataApplication {
            ApplicationType = applicationType,
            TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretPost,
        };

        Assert.Equal(confidential, application.IsConfidential);
    }
}
