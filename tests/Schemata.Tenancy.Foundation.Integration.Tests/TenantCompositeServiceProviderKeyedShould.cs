using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Xunit;

namespace Schemata.Tenancy.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class TenantCompositeServiceProviderKeyedShould
{
    [Fact]
    public async Task Keyed_Overrides_Win_And_Root_Keys_Fall_Back_With_Composite_Factories() {
        const string id = "alpha";
        var services = new ServiceCollection();
        services.AddSingleton<IRootDependency, RootDependency>();
        services.AddKeyedSingleton<IKeyedMarker, RootKeyedMarker>("overridden");
        services.AddKeyedSingleton<IKeyedMarker, RootKeyedMarker>("root-only");

        var options = new SchemataTenancyOptions { TenantOverrides = { [TenantId(id)] = [s => {
                s.AddKeyedSingleton<IKeyedMarker, TenantKeyedMarker>("overridden");
                s.AddKeyedSingleton<IKeyedConsumer, KeyedTypeConsumer>("type");
                s.AddKeyedSingleton<IKeyedConsumer>("factory", (provider, _) => new KeyedFactoryConsumer(provider.GetRequiredService<IRootDependency>()));
            }],
        } };

        using var root    = RegisterTenantManager(services, id).BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor(id));
        var keyed = (IKeyedServiceProvider)lease.Provider;

        Assert.IsType<TenantKeyedMarker>(keyed.GetRequiredKeyedService(typeof(IKeyedMarker), "overridden"));
        Assert.IsType<RootKeyedMarker>(keyed.GetRequiredKeyedService(typeof(IKeyedMarker), "root-only"));
        Assert.IsType<RootDependency>(((IKeyedConsumer)keyed.GetRequiredKeyedService(typeof(IKeyedConsumer), "type")).Dependency);
        Assert.IsType<RootDependency>(((IKeyedConsumer)keyed.GetRequiredKeyedService(typeof(IKeyedConsumer), "factory")).Dependency);

        var overridden = ((IEnumerable<IKeyedMarker>)keyed.GetRequiredKeyedService(typeof(IEnumerable<IKeyedMarker>), "overridden")).ToArray();
        var rootOnly = ((IEnumerable<IKeyedMarker>)keyed.GetRequiredKeyedService(typeof(IEnumerable<IKeyedMarker>), "root-only")).ToArray();
        Assert.Collection(overridden, marker => Assert.IsType<TenantKeyedMarker>(marker));
        Assert.Collection(rootOnly, marker => Assert.IsType<RootKeyedMarker>(marker));
    }

    [Fact]
    public async Task Composite_And_Scopes_Return_Themselves_For_Di_Interfaces_And_Probe_Both_Containers() {
        const string id = "alpha";
        var services = new ServiceCollection();
        services.AddSingleton<IRootDependency, RootDependency>();
        services.AddKeyedSingleton<IKeyedMarker, RootKeyedMarker>("root");

        var options = new SchemataTenancyOptions { TenantOverrides = { [TenantId(id)] = [s => {
                s.AddSingleton<CompositeProbe>();
                s.AddKeyedSingleton<IKeyedMarker, TenantKeyedMarker>("tenant");
            }],
        } };

        using var root    = RegisterTenantManager(services, id).BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor(id));

        var probe = lease.Provider.GetRequiredService<CompositeProbe>();
        Assert.Same(lease.Provider, probe.Provider);
        Assert.Same(lease.Provider, probe.ScopeFactory);
        Assert.Same(lease.Provider, probe.KeyedProvider);
        Assert.Same(lease.Provider, probe.ServiceProbe);
        Assert.Same(lease.Provider, probe.KeyedProbe);
        Assert.True(probe.ServiceProbe.IsService(typeof(CompositeProbe)));
        Assert.True(probe.ServiceProbe.IsService(typeof(IRootDependency)));
        Assert.True(probe.KeyedProbe.IsKeyedService(typeof(IKeyedMarker), "tenant"));
        Assert.True(probe.KeyedProbe.IsKeyedService(typeof(IKeyedMarker), "root"));

        await using var scope = lease.Provider.CreateAsyncScope();
        var scoped = scope.ServiceProvider;
        Assert.Same(scoped, scoped.GetRequiredService<IServiceProvider>());
        Assert.Same(scoped, scoped.GetRequiredService<IServiceScopeFactory>());
        Assert.Same(scoped, scoped.GetRequiredService<IKeyedServiceProvider>());
        Assert.Same(scoped, scoped.GetRequiredService<IServiceProviderIsService>());
        Assert.Same(scoped, scoped.GetRequiredService<IServiceProviderIsKeyedService>());
        Assert.True(((IServiceProviderIsService)scoped).IsService(typeof(IRootDependency)));
        Assert.True(((IServiceProviderIsKeyedService)scoped).IsKeyedService(typeof(IKeyedMarker), "tenant"));
    }

    [Fact]
    public async Task Final_Descriptor_Collection_Is_Wrapped_After_Insert_And_Replace() {
        const string id = "alpha";
        var services = new ServiceCollection();
        services.AddSingleton<IRootDependency, RootDependency>();

        var options = new SchemataTenancyOptions { TenantOverrides = { [TenantId(id)] = [s => {
                s.Insert(0, ServiceDescriptor.Singleton<IInsertedConsumer, InsertedConsumer>());
                s.AddSingleton<IReplacementConsumer, InitialReplacementConsumer>();
                s.Replace(ServiceDescriptor.Singleton<IReplacementConsumer, ReplacementConsumer>());
            }],
        } };

        using var root    = RegisterTenantManager(services, id).BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor(id));

        Assert.IsType<RootDependency>(lease.Provider.GetRequiredService<IInsertedConsumer>().Dependency);
        Assert.IsType<ReplacementConsumer>(lease.Provider.GetRequiredService<IReplacementConsumer>());
        Assert.IsType<RootDependency>(lease.Provider.GetRequiredService<IReplacementConsumer>().Dependency);
    }

    [Fact]
    public async Task Open_Generic_Override_Resolves_Natively_From_Tenant_Container() {
        const string id      = "alpha";
        var          options = new SchemataTenancyOptions { TenantOverrides = { [TenantId(id)] = [s => s.AddSingleton(typeof(IGenericMarker<>), typeof(GenericMarker<>))] } };

        using var root    = RegisterTenantManager(new ServiceCollection(), id).BuildServiceProvider();
        await using var cache   = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor(id));

        Assert.IsType<GenericMarker<string>>(lease.Provider.GetRequiredService<IGenericMarker<string>>());
    }

    [Fact]
    public async Task Invalid_Open_Generic_Descriptor_Is_Rejected_When_Building_Tenant_Container() {
        const string id      = "alpha";
        var          options = new SchemataTenancyOptions { TenantOverrides = { [TenantId(id)] = [s => s.AddSingleton(typeof(IGenericMarker<>), typeof(AbstractGenericMarker<>))] } };

        using var root    = RegisterTenantManager(new ServiceCollection(), id).BuildServiceProvider();
        await using var cache   = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await factory.CreateServiceProviderAsync(UidFor(id)));
        Assert.Contains("open-generic", error.Message);
    }

    [Fact]
    public async Task Leased_Tenant_Scope_Forwards_Asynchronous_Disposal_To_Its_Composite_And_Lease() {
        const string id = "alpha";
        var singleton = new Mock<IAsyncDisposable>();
        singleton.Setup(disposable => disposable.DisposeAsync()).Returns(ValueTask.CompletedTask);
        var options = new SchemataTenancyOptions { TenantOverrides = { [TenantId(id)] = [s => s.AddSingleton<IAsyncDisposable>(_ => singleton.Object)] } };

        using var root    = RegisterTenantManager(new ServiceCollection(), id).BuildServiceProvider();
        await using var cache   = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        var scopes  = new SchemataTenantServiceScopeFactory<SchemataTenant>(root, factory);
        var scope   = await scopes.CreateAsync(new TenantIdentity(UidFor(id)));
        _ = scope.ServiceProvider.GetRequiredService<IAsyncDisposable>();

        await cache.RemoveAsync(TenantId(id));
        await ((IAsyncDisposable)scope).DisposeAsync();

        singleton.Verify(disposable => disposable.DisposeAsync(), Times.Once);
    }

    [Theory]
    [InlineData("named")]
    [InlineData("fallback")]
    public async Task Closed_And_Open_Keyed_Activation_Share_The_Requested_Key(string key) {
        const string id = "alpha";
        var disposed = new List<string>();
        var services = new ServiceCollection().AddSingleton(disposed);
        var options = new SchemataTenancyOptions();
        options.DynamicOverrides.Add((_, tenant, _) => {
            tenant.AddKeyedScoped<IKeyCapture<int>, KeyCapture<int>>(KeyedService.AnyKey);
            tenant.AddKeyedScoped(typeof(IKeyCapture<>), KeyedService.AnyKey, typeof(OpenKeyCapture<>));
            tenant.AddKeyedScoped<IKeyCapture<int>, KeyCapture<int>>("named");
            tenant.AddKeyedScoped(typeof(IKeyCapture<>), "named", typeof(OpenKeyCapture<>));
            tenant.AddKeyedScoped<IKeyCapture<int>>("named", (provider, actual) =>
                new KeyCapture<int>($"factory:{actual}", provider.GetRequiredService<List<string>>()));
        });

        await using var root = RegisterTenantManager(services, id).BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(options));
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor(id));

        IKeyCapture<int> closed;
        IKeyCapture<string> open;
        await using (var scope = lease.Provider.CreateAsyncScope()) {
            var provider = scope.ServiceProvider;
            var expected = key == "named" ? "factory:named" : key;
            closed = provider.GetRequiredKeyedService<IKeyCapture<int>>(key);
            open = provider.GetRequiredKeyedService<IKeyCapture<string>>(key);
            Assert.Equal(expected, closed.Key);
            Assert.Equal(key, open.Key);
            Assert.Same(closed, provider.GetRequiredKeyedService<IKeyCapture<int>>(key));
            Assert.Same(open, provider.GetRequiredKeyedService<IKeyCapture<string>>(key));

            if (key == "named") {
                foreach (var lookup in new[] { key, KeyedService.AnyKey }) {
                    Assert.Collection(provider.GetKeyedServices<IKeyCapture<int>>(lookup),
                        value => Assert.Equal("named", Assert.IsType<KeyCapture<int>>(value).Key),
                        value => Assert.Equal("named", Assert.IsType<OpenKeyCapture<int>>(value).Key),
                        value => Assert.Same(closed, value));
                }
            } else {
                Assert.Empty(provider.GetKeyedServices<IKeyCapture<int>>(key));
            }
        }

        Assert.Contains($"String:{key}", disposed);
        Assert.Contains($"Int32:{closed.Key}", disposed);
        await using var next = lease.Provider.CreateAsyncScope();
        Assert.NotSame(closed, next.ServiceProvider.GetRequiredKeyedService<IKeyCapture<int>>(key));
        Assert.NotSame(open, next.ServiceProvider.GetRequiredKeyedService<IKeyCapture<string>>(key));
    }

    [Theory]
    [InlineData(null, "host", "ordinary")]
    [InlineData("exact", "tenant-exact", "exact")]
    [InlineData("other", "host-other", "other")]
    public async Task Use_Each_Parameter_Lookup_Mode_And_Dispose_Closed_And_Open_Activations(
        string? key, string inherited, string serviceKey
    ) {
        const string id = "alpha";
        var disposed = new List<string>();
        var services = new ServiceCollection()
            .AddSingleton(disposed)
            .AddSingleton(new Lookup("host"))
            .AddSingleton("ordinary")
            .AddKeyedSingleton("exact", new Lookup("host-exact"))
            .AddKeyedSingleton("other", new Lookup("host-other"))
            .AddKeyedSingleton("explicit", new Lookup("host-explicit"));
        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId(id)] = [s => {
                    s.AddKeyedSingleton("exact", new Lookup("tenant-exact"));
                    s.AddScoped<LookupConsumer<int>>();
                    s.AddScoped(typeof(LookupConsumer<>));
                    s.AddKeyedScoped<LookupConsumer<int>>("exact");
                    s.AddKeyedScoped(typeof(LookupConsumer<>), "exact");
                    s.AddKeyedScoped<LookupConsumer<int>>(KeyedService.AnyKey);
                    s.AddKeyedScoped(typeof(LookupConsumer<>), KeyedService.AnyKey);
                }],
            },
        };

        await using var root = RegisterTenantManager(services, id).BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(options));
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor(id));

        await using (var scope = lease.Provider.CreateAsyncScope()) {
            var provider = scope.ServiceProvider;
            var closed = key is null ? provider.GetRequiredService<LookupConsumer<int>>()
                : provider.GetRequiredKeyedService<LookupConsumer<int>>(key);
            var open = key is null ? provider.GetRequiredService<LookupConsumer<string>>()
                : provider.GetRequiredKeyedService<LookupConsumer<string>>(key);

            Assert.Equal((serviceKey, "host", inherited, "host-explicit", "host"), closed.Values);
            Assert.Equal((serviceKey, "host", inherited, "host-explicit", "host"), open.Values);
        }

        Assert.Equal([$"String:{serviceKey}", $"Int32:{serviceKey}"], disposed);
    }

    [Fact]
    public async Task Resolve_A_Value_Type_ServiceKey_From_The_Ordinary_Default_Or_The_Actual_Key() {
        const string id = "alpha";
        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId(id)] = [s => {
                    s.AddScoped<BudgetConsumer<int>>();
                    s.AddScoped(typeof(BudgetConsumer<>));
                    s.AddKeyedScoped<BudgetConsumer<int>>(29);
                    s.AddKeyedScoped(typeof(BudgetConsumer<>), 29);
                }],
            },
        };

        await using var root = RegisterTenantManager(new ServiceCollection(), id).BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(options));
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor(id));
        await using var scope = lease.Provider.CreateAsyncScope();
        var provider = scope.ServiceProvider;

        Assert.Equal(17, provider.GetRequiredService<BudgetConsumer<int>>().Budget);
        Assert.Equal(17, provider.GetRequiredService<BudgetConsumer<string>>().Budget);
        Assert.Equal(29, provider.GetRequiredKeyedService<BudgetConsumer<int>>(29).Budget);
        Assert.Equal(29, provider.GetRequiredKeyedService<BudgetConsumer<string>>(29).Budget);
    }

    private sealed record Lookup(string Name);

    private sealed class LookupConsumer<T>(
        [ServiceKey] string key, Lookup ordinary, [FromKeyedServices] Lookup inherited,
        [FromKeyedServices("explicit")] Lookup explicitlyKeyed, [FromKeyedServices(null)] Lookup explicitlyUnkeyed,
        List<string> disposed
    ) : IDisposable
    {
        public (string Key, string Ordinary, string Inherited, string Explicit, string NullKey) Values { get; } =
            (key, ordinary.Name, inherited.Name, explicitlyKeyed.Name, explicitlyUnkeyed.Name);

        public void Dispose() => disposed.Add($"{typeof(T).Name}:{key}");
    }

    private sealed class BudgetConsumer<T>([ServiceKey] int budget = 17)
    {
        public int Budget { get; } = budget;
    }

    private interface IKeyCapture<T>
    {
        string Key { get; }
    }

    private class KeyCapture<T>([ServiceKey] string key, List<string> disposed) : IKeyCapture<T>, IDisposable
    {
        public string Key { get; } = key;
        public void Dispose() => disposed.Add($"{typeof(T).Name}:{Key}");
    }

    private sealed class OpenKeyCapture<T>([ServiceKey] string key, List<string> disposed) : KeyCapture<T>(key, disposed);

    private static IServiceCollection RegisterTenantManager(IServiceCollection services, string id) {
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        manager.Setup(m => m.FindByTenantId(UidFor(id), It.IsAny<CancellationToken>())).ReturnsAsync(TenantFor(id));
        services.AddSingleton(manager.Object);
        return services;
    }

    private static SchemataTenant TenantFor(string label) {
        return new() { Uid = UidFor(label), Timestamp = Guid.NewGuid() };
    }

    private static Guid UidFor(string label) {
        Span<byte> bytes = stackalloc byte[16];
        System.Text.Encoding.ASCII.GetBytes(label.PadRight(16, '-'), bytes);
        return new(bytes);
    }

    private static string TenantId(string label) {
        return UidFor(label).ToString();
    }

    private interface IGenericMarker<T>;

    private interface IInsertedConsumer
    {
        IRootDependency Dependency { get; }
    }

    private interface IKeyedConsumer
    {
        IRootDependency Dependency { get; }
    }

    private interface IKeyedMarker;

    private interface IReplacementConsumer
    {
        IRootDependency Dependency { get; }
    }

    private interface IRootDependency;

    private sealed class CompositeProbe(
        IServiceProvider              provider,
        IServiceScopeFactory          scopeFactory,
        IKeyedServiceProvider         keyedProvider,
        IServiceProviderIsService     serviceProbe,
        IServiceProviderIsKeyedService keyedProbe
    )
    {
        public IKeyedServiceProvider          KeyedProvider { get; } = keyedProvider;
        public IServiceProviderIsKeyedService KeyedProbe    { get; } = keyedProbe;
        public IServiceProvider               Provider      { get; } = provider;
        public IServiceProviderIsService      ServiceProbe  { get; } = serviceProbe;
        public IServiceScopeFactory           ScopeFactory  { get; } = scopeFactory;
    }

    private sealed class GenericMarker<T> : IGenericMarker<T>;

    private abstract class AbstractGenericMarker<T> : IGenericMarker<T>;

    private sealed class InitialReplacementConsumer(IRootDependency dependency) : IReplacementConsumer
    {
        public IRootDependency Dependency { get; } = dependency;
    }

    private sealed class InsertedConsumer(IRootDependency dependency) : IInsertedConsumer
    {
        public IRootDependency Dependency { get; } = dependency;
    }

    private sealed class KeyedFactoryConsumer(IRootDependency dependency) : IKeyedConsumer
    {
        public IRootDependency Dependency { get; } = dependency;
    }

    private sealed class KeyedTypeConsumer(IRootDependency dependency) : IKeyedConsumer
    {
        public IRootDependency Dependency { get; } = dependency;
    }

    private sealed class ReplacementConsumer(IRootDependency dependency) : IReplacementConsumer
    {
        public IRootDependency Dependency { get; } = dependency;
    }

    private sealed class RootDependency : IRootDependency;

    private sealed class RootKeyedMarker : IKeyedMarker;

    private sealed class TenantKeyedMarker : IKeyedMarker;
}
