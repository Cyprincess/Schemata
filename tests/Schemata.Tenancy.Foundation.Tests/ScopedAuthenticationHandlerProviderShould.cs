using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Moq;
using Schemata.Tenancy.Foundation.State;
using Xunit;

namespace Schemata.Tenancy.Foundation.Tests;

[Trait("Layer", "Unit")]
public sealed class ScopedAuthenticationHandlerProviderShould
{
    [Fact]
    public async Task Return_No_Handler_For_An_Unregistered_Scheme() {
        const string unknown = "unregistered";
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        var schemes = new Mock<IAuthenticationSchemeProvider>();
        schemes.Setup(value => value.GetSchemeAsync(unknown)).ReturnsAsync((AuthenticationScheme?)null);
        var provider = new ScopedAuthenticationHandlerProvider(services.Object, schemes.Object);

        Assert.Null(await provider.GetHandlerAsync(new DefaultHttpContext(), unknown));
    }
}
