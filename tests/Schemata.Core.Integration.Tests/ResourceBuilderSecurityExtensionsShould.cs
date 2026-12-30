using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Core.Building;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Core.Integration.Tests;

public sealed class ResourceBuilderSecurityExtensionsShould
{
    [Fact]
    public void Chain_On_The_Same_Builder_And_Apply_Its_Authentication_Scheme() {
        var services = new ServiceCollection();
        var builder = new SchemataResourceBuilder(new(), services);

        SchemataResourceBuilder configured = builder.WithAuthentication("inventory-auth").WithAuthorization();
        using var provider = services.BuildServiceProvider();

        Assert.Same(builder, configured);
        Assert.Equal("inventory-auth", provider.GetRequiredService<IOptions<SchemataResourceOptions>>().Value.AuthenticationScheme);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reject_A_Builder_Without_Its_Own_Security_Registration(bool registerAnotherBuilder) {
        var options = new SchemataOptions();
        if (registerAnotherBuilder) {
            _ = new SchemataResourceBuilder(options, new ServiceCollection());
        }

        var unregistered = new UnregisteredBuilder(options);
        var authentication = Assert.Throws<InvalidOperationException>(() => unregistered.WithAuthentication());
        var authorization = Assert.Throws<InvalidOperationException>(() => unregistered.WithAuthorization());

        Assert.Contains(nameof(ResourceSecurityRegistration), authentication.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(ResourceSecurityRegistration), authorization.Message, StringComparison.Ordinal);
    }

    private sealed class UnregisteredBuilder(SchemataOptions options) : IResourceBuilder
    {
        public SchemataOptions Schemata => options;

        public IServiceCollection Services { get; } = new ServiceCollection();
    }
}
