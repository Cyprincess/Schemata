using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Moq;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Tenancy;
using Xunit;

namespace Schemata.Tenancy.Dispatch.Tests;

public sealed class TenantContextRestoreShould
{
    [Theory]
    [InlineData(false, "00000000-0000-0000-0000-000000000001")]
    [InlineData(true, "host")]
    public async Task Restore_Rejects_A_Different_Tenant_But_Accepts_The_Issuing_Scope(bool host, string captured) {
        var identity = host ? TenantIdentity.Host : new TenantIdentity(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var other = new TenantIdentity(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        var issuer = Provider(identity);
        var recipient = Provider(other);
        var propagator = new TenantMessageContextPropagator();
        var items = new Dictionary<string, string?> { [TenancyConstants.Messaging.TenantIdKey] = captured };

        await propagator.RestoreAsync(items, issuer);
        await Assert.ThrowsAsync<TenantResolveException>(() => propagator.RestoreAsync(items, recipient).AsTask());
    }

    private static IServiceProvider Provider(TenantIdentity identity) {
        var services = new Mock<IServiceProvider>(MockBehavior.Strict);
        services.Setup(provider => provider.GetService(typeof(TenantIdentity))).Returns(identity);
        return services.Object;
    }
}
