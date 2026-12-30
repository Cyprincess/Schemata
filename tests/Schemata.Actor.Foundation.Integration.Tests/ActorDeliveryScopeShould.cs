using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Dispatch;
using Moq;
using Schemata.Actor.Foundation.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Actor.Foundation.Integration.Tests;

public class ActorDeliveryScopeShould
{
    [Fact]
    public async Task Failed_Delivery_Restore_Preserves_Activation_And_Subsequent_Ask() {
        var failure = new InvalidOperationException("delivery restore");
        var propagator = new Mock<IMessageContextPropagator>();
        propagator.Setup(value => value.RestoreAsync(It.IsAny<IReadOnlyDictionary<string, string?>>(), It.IsAny<IServiceProvider>(), It.IsAny<CancellationToken>()))
            .Returns((IReadOnlyDictionary<string, string?> items, IServiceProvider _, CancellationToken _) =>
                items.ContainsKey("invalid") ? ValueTask.FromException(failure) : ValueTask.CompletedTask);
        var (system, _, root) = ActorSystemFactory.Create(services => services.AddScoped(_ => propagator.Object));
        using var owned = (ServiceProvider)root;
        var actor = await system.SpawnAsync(new("restore", "same"), new(typeof(IdentityActor)));
        var before = await actor.AskAsync<WhoAmI, Guid>(root, new());
        var context = new MessageContext(new Dictionary<string, string?> { ["invalid"] = "yes" });
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => actor.AskAsync<WhoAmI, Guid>(root, new(), context).AsTask()));
        Assert.Equal(before, await actor.AskAsync<WhoAmI, Guid>(root, new()));
        await system.StopAsync(actor.Id);
    }
}
