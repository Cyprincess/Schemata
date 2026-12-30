using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Xunit;

namespace Schemata.Tenancy.Dispatch.Integration.Tests;

[Trait("Layer", "Integration")]
public class TenantMessageExecutionScopeFactoryShould
{
    [Fact]
    public async Task Final_Scope_Uses_Explicit_Tenant_Constructor_Dependencies_And_Restores_Identity() {
        var tenant = new SchemataTenant { Uid = Guid.NewGuid(), Timestamp = Guid.NewGuid(), DisplayName = "tenant" };
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(m => m.FindByTenantId(tenant.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);
        var services = new ServiceCollection();
        var disposed = new List<Guid?>();
        services.AddSingleton(disposed);
        services.AddSingleton(manager.Object);
        services.AddScoped(typeof(TenantIdentity), _ => TenantIdentity.Host);
        services.AddSingleton<ITenantProviderCache, MemoryCacheTenantProviderCache>();
        services.AddSingleton<ITenantServiceProviderFactory<SchemataTenant>, SchemataTenantServiceProviderFactory<SchemataTenant>>();
        services.AddSingleton<ITenantServiceScopeFactory<SchemataTenant>, SchemataTenantServiceScopeFactory<SchemataTenant>>();
        services.AddSingleton<IMessageContextPropagator, TenantMessageContextPropagator>();
        services.AddSingleton<IMessageExecutionScopeFactory, TenantMessageExecutionScopeFactory<SchemataTenant>>();
        services.AddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>();
        services.AddOptions<SchemataTenancyOptions>().Configure(options => options.TenantOverrides[tenant.Uid.ToString()] = [registrations => {
            registrations.AddScoped<Consumer>();
            registrations.AddScoped<IMessageContextPropagator, SelectedPropagator>();
        }]);
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var factory = new TenantMessageExecutionScopeFactory<SchemataTenant>(root.GetRequiredService<IServiceScopeFactory>());
        var context = new MessageContext(new Dictionary<string, string?> { [TenancyConstants.Messaging.TenantIdKey] = tenant.Uid.ToString("D") });
        var captured = await root.GetRequiredService<IMessageExecutionScopeRunner>().RunAsync(context,
            (provider, _) => ValueTask.FromResult(MessageContexts.Capture(provider)));
        Assert.Equal("tenant", captured.Items["test.selected"]);
        Assert.Equal(tenant.Uid.ToString("D"), captured.Items[TenancyConstants.Messaging.TenantIdKey]);
        Assert.Equal(tenant.Uid, Assert.Single(disposed));

        Consumer consumer;
        var first = await factory.CreateAsync(context);
        await using (var owned = first) {
            await first.RestoreAsync(context);
            consumer = first.Services.GetRequiredService<Consumer>();
            Assert.Equal("tenant", consumer.Name);
            Assert.Equal(new TenantIdentity(tenant.Uid), first.Services.GetRequiredService<TenantIdentity>());
            Assert.Same(consumer, first.Services.GetRequiredService<Consumer>());
        }
        Assert.True(consumer.Disposed);
        var second = await factory.CreateAsync(context);
        await using (var owned = second) {
            await second.RestoreAsync(context);
            Assert.NotSame(consumer, second.Services.GetRequiredService<Consumer>());
        }
    }

    [Fact]
    public async Task Host_Preparation_Restores_Against_The_Final_Provider() {
        var scopes = new Mock<ITenantServiceScopeFactory<SchemataTenant>>(MockBehavior.Strict);
        using var bootstrap = new ServiceCollection().AddSingleton(scopes.Object).BuildServiceProvider();
        using var host = new ServiceCollection().AddScoped(typeof(TenantIdentity), _ => TenantIdentity.Host)
            .AddSingleton<IMessageContextPropagator, TenantMessageContextPropagator>().BuildServiceProvider();
        scopes.Setup(value => value.CreateAsync(TenantIdentity.Host, default)).Returns(async () => {
            await Task.Yield();
            return host.CreateAsyncScope();
        });
        var factory = new TenantMessageExecutionScopeFactory<SchemataTenant>(bootstrap.GetRequiredService<IServiceScopeFactory>());
        await using var prepared = await factory.CreateAsync(null);
        await prepared.RestoreAsync(new(new Dictionary<string, string?>()));
        Assert.Equal(TenantIdentity.Host, prepared.Services.GetRequiredService<TenantIdentity>());
    }

    [Theory]
    [InlineData(null, "host")]
    [InlineData("00000000-0000-0000-0000-000000000001", "00000000-0000-0000-0000-000000000001")]
    public async Task Capture_And_Restore_Use_Explicit_Source_And_Target_Scopes(string? uid, string expected) {
        var identity = uid is null ? TenantIdentity.Host : new TenantIdentity(Guid.Parse(uid));
        var other = new TenantIdentity(Guid.Parse("00000000-0000-0000-0000-000000000002"));
        await using var issuer = BuildProvider(identity);
        await using var recipient = BuildProvider(other);
        await using var source = issuer.CreateAsyncScope();
        await using var matching = new MessageExecutionScope(issuer.CreateAsyncScope());
        await using var different = new MessageExecutionScope(recipient.CreateAsyncScope());

        var captured = MessageContexts.Capture(source.ServiceProvider);
        Assert.Equal(expected, captured.Items[TenancyConstants.Messaging.TenantIdKey]);
        await matching.RestoreAsync(captured);
        await Assert.ThrowsAsync<TenantResolveException>(() => different.RestoreAsync(captured).AsTask());
        Assert.Equal(other, different.Services.GetRequiredService<TenantIdentity>());

        static ServiceProvider BuildProvider(TenantIdentity identity) => new ServiceCollection()
            .AddScoped(typeof(TenantIdentity), _ => identity)
            .AddScoped<IMessageContextPropagator, TenantMessageContextPropagator>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    public sealed class Consumer(SchemataTenant tenant) : IDisposable
    {
        public string? Name => tenant.DisplayName;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    public sealed class SelectedPropagator(Consumer consumer, TenantIdentity identity, List<Guid?> disposed) : IMessageContextPropagator, IAsyncDisposable
    {
        private bool _restored;
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            Assert.True(_restored);
            Assert.Equal(identity, source.GetRequiredService<TenantIdentity>());
            items["test.selected"] = consumer.Name;
        }
        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            Assert.Equal(identity, target.GetRequiredService<TenantIdentity>());
            _restored = true;
            return ValueTask.CompletedTask;
        }
        public async ValueTask DisposeAsync() {
            await Task.Yield();
            disposed.Add(identity.Uid);
        }
    }
}
