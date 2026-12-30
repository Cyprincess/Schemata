using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Dispatch.Runtime;
using Xunit;

namespace Schemata.Dispatch.Integration.Tests;

public sealed class MessageScopeRestoreShould
{
    [Fact]
    public async Task Restore_Failure_Disposes_The_Created_Scope_Without_Running_The_Delivery() {
        var failure = new InvalidOperationException("message cannot be restored");
        var trail = new List<string>();
        var services = new ServiceCollection();
        services.AddScoped(_ => new DeliveryDependency(trail));
        services.AddScoped<IMessageContextPropagator>(provider => {
            _ = provider.GetRequiredService<DeliveryDependency>();
            var propagator = new Mock<IMessageContextPropagator>(MockBehavior.Strict);
            propagator.Setup(value => value.RestoreAsync(It.IsAny<IReadOnlyDictionary<string, string?>>(), provider, It.IsAny<CancellationToken>()))
                .Returns((IReadOnlyDictionary<string, string?> items, IServiceProvider _, CancellationToken _) => {
                    trail.Add("restore");
                    return items.ContainsKey("invalid") ? ValueTask.FromException(failure) : ValueTask.CompletedTask;
                });
            return propagator.Object;
        });
        await using var root = services.BuildServiceProvider();
        var runner = new MessageExecutionScopeRunner(new MessageExecutionScopeFactory(root.GetRequiredService<IServiceScopeFactory>()));
        Task<int> Deliver(MessageContext context) => runner.RunAsync(context, (provider, _) => {
            provider.GetRequiredService<DeliveryDependency>();
            trail.Add("deliver");
            return ValueTask.FromResult(3);
        }).AsTask();

        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => Deliver(new(new Dictionary<string, string?> { ["invalid"] = "yes" }))));
        Assert.Equal(["restore", "dispose"], trail);
        trail.Clear();
        Assert.Equal(3, await Deliver(new(new Dictionary<string, string?>())));
        Assert.Equal(["restore", "deliver", "dispose"], trail);
    }

    private sealed class DeliveryDependency(List<string> trail) : IDisposable
    {
        public void Dispose() => trail.Add("dispose");
    }
}
