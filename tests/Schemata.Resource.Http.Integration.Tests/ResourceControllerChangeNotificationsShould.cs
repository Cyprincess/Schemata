using System.Linq;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Schemata.Core.Building;
using Xunit;

namespace Schemata.Resource.Http.Integration.Tests;

public class ResourceControllerChangeNotificationsShould
{
    [Fact]
    public void Repeated_Installation_Publishes_One_Action_Change_And_Preserves_Host_Changes() {
        using var hostChange = new System.Threading.CancellationTokenSource();
        var services = new ServiceCollection();
        services.AddSingleton<IActionDescriptorChangeProvider>(new HostChange(hostChange.Token));
        services.AddSingleton(new ResourceRegistry());
        services.AddSchemataHttpResources();
        services.AddSchemataHttpResources();
        using var provider = services.BuildServiceProvider();
        var resource = provider.GetRequiredService<ResourceControllerFeatureProvider>();
        var changes = provider.GetServices<IActionDescriptorChangeProvider>().Select(p => p.GetChangeToken()).ToArray();
        var changesBeforeCommit = 0;
        var callbacks = changes.Select(token => token.RegisterChangeCallback(_ => changesBeforeCommit++, null)).ToArray();
        try {
            Assert.Equal(0, changesBeforeCommit);
            resource.Commit();
            Assert.Equal(1, changesBeforeCommit);
            hostChange.Cancel();
            Assert.Equal(2, changesBeforeCommit);
        } finally {
            foreach (var callback in callbacks) callback.Dispose();
        }
    }

    private sealed class HostChange(System.Threading.CancellationToken token) : IActionDescriptorChangeProvider
    {
        public IChangeToken GetChangeToken() => new CancellationChangeToken(token);
    }
}
