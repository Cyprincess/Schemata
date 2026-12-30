using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Tenancy.Foundation;
using Schemata.Tenancy.Foundation.Services;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;
using Xunit;

namespace Schemata.Tenancy.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class TenantOpenGenericRegistryShould
{
    [Fact]
    public async Task Incompatible_Constraint_Open_Generic_Skips_To_Host_Fallback_Without_Throwing() {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(IRepo<>), typeof(HostRepo<>));

        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [
                    s => {
                        s.AddSingleton(typeof(IRepo<>), typeof(StructOnlyRepo<>));
                        s.AddSingleton(typeof(IConstrainedValidator<>), typeof(StructOnlyValidator<>));
                    },
                ],
            },
        };

        using var root    = RegisterTenants(services, "alpha").BuildServiceProvider();
        await using var cache   = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));

        Assert.IsType<StructOnlyRepo<int>>(lease.Provider.GetRequiredService<IRepo<int>>());
        Assert.IsType<HostRepo<string>>(lease.Provider.GetRequiredService<IRepo<string>>());
        Assert.IsType<HostRepo<int?>>(lease.Provider.GetRequiredService<IRepo<int?>>());

        var probe = lease.Provider.GetRequiredService<IServiceProviderIsService>();
        Assert.True(probe.IsService(typeof(IConstrainedValidator<int>)));
        Assert.False(probe.IsService(typeof(IConstrainedValidator<string>)));
        Assert.False(probe.IsService(typeof(IConstrainedValidator<int?>)));
        Assert.Null(lease.Provider.GetService<IConstrainedValidator<string>>());
    }

    [Fact]
    public async Task Open_Generic_Lifetimes_And_Reverse_Disposal_Match_DI_Semantics() {
        var log     = new List<string>();
        var services = new ServiceCollection();
        services.AddSingleton(log);

        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [
                    s => {
                        s.AddSingleton(typeof(ISingletonTracked<>), typeof(SingletonTracked<>));
                        s.AddScoped(typeof(IScopedTracked<>), typeof(ScopedTracked<>));
                        s.AddTransient(typeof(ITransientTracked<>), typeof(TransientTracked<>));
                        s.AddScoped(typeof(IAsyncOnlyTracked<>), typeof(AsyncOnlyTracked<>));
                    },
                ],
            },
        };

        using var root  = RegisterTenants(services, "alpha").BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));

        await using (var scope1 = lease.Provider.CreateAsyncScope()) {
            var s1 = scope1.ServiceProvider.GetRequiredService<ISingletonTracked<int>>();
            var s2 = scope1.ServiceProvider.GetRequiredService<ISingletonTracked<string>>();
            var sc1 = scope1.ServiceProvider.GetRequiredService<IScopedTracked<int>>();
            var sc1Again = scope1.ServiceProvider.GetRequiredService<IScopedTracked<int>>();
            var tr1 = scope1.ServiceProvider.GetRequiredService<ITransientTracked<int>>();
            var tr2 = scope1.ServiceProvider.GetRequiredService<ITransientTracked<int>>();

            Assert.Same(sc1, sc1Again);
            Assert.NotSame(tr1, tr2);
            Assert.Same(s1, lease.Provider.GetRequiredService<ISingletonTracked<int>>());
            Assert.NotNull(s2);
        }

        Assert.Equal(["transient:Int32", "transient:Int32", "scoped:Int32"], log);
        log.Clear();

        await using (var scope2 = lease.Provider.CreateAsyncScope()) {
            _ = scope2.ServiceProvider.GetRequiredService<IScopedTracked<string>>();
            _ = scope2.ServiceProvider.GetRequiredService<ITransientTracked<string>>();
        }
        Assert.Equal(["transient:String", "scoped:String"], log);
        log.Clear();

        using (var syncScope = lease.Provider.CreateScope()) {
            _ = syncScope.ServiceProvider.GetRequiredService<IScopedTracked<int>>();
            _ = syncScope.ServiceProvider.GetRequiredService<ITransientTracked<int>>();
        }
        Assert.Equal(["transient:Int32", "scoped:Int32"], log);
        log.Clear();

        await using (var asyncScope = lease.Provider.CreateAsyncScope()) {
            _ = asyncScope.ServiceProvider.GetRequiredService<IAsyncOnlyTracked<int>>();
            Assert.Throws<InvalidOperationException>(asyncScope.Dispose);
            Assert.Empty(log);
        }
        Assert.Equal(["async-only:Int32"], log);
        log.Clear();

        _ = lease.Provider.GetRequiredService<ITransientTracked<Guid>>();
        await lease.DisposeAsync();
        await cache.DisposeAsync();

        Assert.Equal(["transient:Guid", "singleton:String", "singleton:Int32"], log);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mixed_Open_And_Closed_Services_Unwind_In_Reverse_Activation_Order(bool singleton) {
        var log = new List<string>();
        var external = new ClosedDependency(log);
        var services = new ServiceCollection().AddSingleton(log);
        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [
                    s => {
                        var lifetime = singleton ? ServiceLifetime.Singleton : ServiceLifetime.Scoped;
                        s.Add(new ServiceDescriptor(typeof(IMixedDependency<>), typeof(MixedDependency<>), lifetime));
                        s.Add(new ServiceDescriptor(typeof(ClosedConsumer), typeof(ClosedConsumer), lifetime));
                        s.Add(new ServiceDescriptor(typeof(IMixedConsumer<>), typeof(MixedConsumer<>), lifetime));
                        s.Add(new ServiceDescriptor(typeof(ClosedDependency), typeof(ClosedDependency), lifetime));
                        s.AddKeyedSingleton("external", external);
                    },
                ],
            },
        };

        using var root = RegisterTenants(services, "alpha").BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions()));
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));
        var scope = singleton ? null : lease.Provider.CreateScope();
        var provider = scope?.ServiceProvider ?? lease.Provider;
        Assert.Same(external, provider.GetRequiredKeyedService<ClosedDependency>("external"));
        _ = provider.GetRequiredService<ClosedConsumer>();
        _ = provider.GetRequiredService<IMixedConsumer<int>>();

        if (scope is null) {
            await lease.DisposeAsync();
            await cache.DisposeAsync();
        } else {
            await ((IAsyncDisposable)scope).DisposeAsync();
        }

        Assert.Equal(["async:open-consumer", "async:closed-dependency",
                      "async:closed-consumer", "async:open-dependency"], log);
    }

    [Fact]
    public async Task Mixed_Disposal_Continues_After_Failures() {
        var log = new List<string>();
        var services = new ServiceCollection().AddSingleton(log);
        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [
                    s => {
                        s.AddScoped(typeof(IMixedDependency<>), typeof(MixedDependency<>));
                        s.AddScoped(typeof(IFailingDisposal<>), typeof(OpenFailingDisposal<>));
                        s.AddScoped<ClosedFailingDisposal>();
                    },
                ],
            },
        };
        using var root = RegisterTenants(services, "alpha").BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions()));
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));
        var scope = lease.Provider.CreateAsyncScope();
        _ = scope.ServiceProvider.GetRequiredService<ClosedFailingDisposal>();

        var error = await Assert.ThrowsAsync<AggregateException>(() => scope.DisposeAsync().AsTask());
        Assert.Equal(["closed", "open"], error.InnerExceptions.Select(failure => failure.Message));
        Assert.Equal(["async:open-dependency"], log);
        await scope.DisposeAsync();
    }

    private sealed class ClosedFailingDisposal(IFailingDisposal<int> dependency) : IDisposable
    {
        public void Dispose() {
            Assert.False(dependency.Disposed);
            throw new InvalidOperationException("closed");
        }
    }

    private interface IFailingDisposal<T> { bool Disposed { get; } }

    private sealed class OpenFailingDisposal<T>(IMixedDependency<T> dependency) : IFailingDisposal<T>, IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() {
            Assert.False(Disposed);
            Assert.False(dependency.Disposed);
            Disposed = true;
            throw new InvalidOperationException("open");
        }
    }

    private abstract class MixedDisposable(List<string> log, string name) : IDisposable, IAsyncDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Release("sync");

        public ValueTask DisposeAsync() {
            Release("async");
            return ValueTask.CompletedTask;
        }

        private void Release(string mode) {
            Assert.False(Disposed);
            Disposed = true;
            log.Add($"{mode}:{name}");
        }
    }

    private interface IMixedDependency<T> { bool Disposed { get; } }

    private sealed class MixedDependency<T>(List<string> log) : MixedDisposable(log, "open-dependency"), IMixedDependency<T>;

    private sealed class ClosedDependency(List<string> log) : MixedDisposable(log, "closed-dependency");

    private sealed class ClosedConsumer : MixedDisposable
    {
        public ClosedConsumer(List<string> log, IMixedDependency<int> dependency) : base(log, "closed-consumer") {
            Assert.False(dependency.Disposed);
        }
    }

    private interface IMixedConsumer<T>;

    private sealed class MixedConsumer<T> : MixedDisposable, IMixedConsumer<T>
    {
        public MixedConsumer(List<string> log, ClosedDependency dependency) : base(log, "open-consumer") {
            Assert.False(dependency.Disposed);
        }
    }

    [Fact]
    public async Task Open_Generic_Constructor_Parameters_Resolve_From_Composite_And_Scope() {
        var services = new ServiceCollection();
        services.AddSingleton<IHostOnlyDep, HostOnlyDep>();
        services.AddSingleton<IDependency, HostDependency>();

        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [
                    s => {
                        s.AddScoped<IDependency, TenantDependency>();
                        s.AddScoped(typeof(IConsumer<>), typeof(CompositeConsumer<>));
                    },
                ],
            },
        };

        using var root    = RegisterTenants(services, "alpha").BuildServiceProvider();
        await using var cache   = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));

        await using var scope = lease.Provider.CreateAsyncScope();
        var consumer = Assert.IsType<CompositeConsumer<string>>(scope.ServiceProvider.GetRequiredService<IConsumer<string>>());
        Assert.IsType<HostOnlyDep>(consumer.HostOnly);
        Assert.IsType<TenantDependency>(consumer.Dependency);
    }

    [Fact]
    public async Task Keyed_Open_Generic_Services_And_AnyKey_Resolve_And_Probe() {
        var services = new ServiceCollection();
        services.AddKeyedSingleton(typeof(IRepo<>), "host-only", typeof(HostRepo<>));
        services.AddKeyedSingleton(typeof(IRepo<>), "shared", typeof(HostRepo<>));

        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [
                    s => {
                        s.AddKeyedSingleton(typeof(IRepo<>), "shared", typeof(TenantRepo<>));
                        s.AddKeyedScoped(typeof(IKeyedAny<>), KeyedService.AnyKey, typeof(AnyKeyImpl<>));
                    },
                ],
            },
        };

        using var root    = RegisterTenants(services, "alpha").BuildServiceProvider();
        await using var cache   = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));

        await using var scope = lease.Provider.CreateAsyncScope();
        var keyed = (IKeyedServiceProvider)scope.ServiceProvider;
        var probe = (IServiceProviderIsKeyedService)scope.ServiceProvider;

        Assert.IsType<TenantRepo<string>>(keyed.GetRequiredKeyedService(typeof(IRepo<string>), "shared"));
        Assert.IsType<HostRepo<string>>(keyed.GetRequiredKeyedService(typeof(IRepo<string>), "host-only"));
        Assert.IsType<AnyKeyImpl<int>>(keyed.GetRequiredKeyedService(typeof(IKeyedAny<int>), "arbitrary"));
        Assert.True(probe.IsKeyedService(typeof(IRepo<string>), "shared"));
        Assert.True(probe.IsKeyedService(typeof(IRepo<string>), "host-only"));
        Assert.True(probe.IsKeyedService(typeof(IKeyedAny<int>), "arbitrary"));

        var sharedAll = ((IEnumerable<IRepo<string>>)keyed.GetRequiredKeyedService(typeof(IEnumerable<IRepo<string>>), "shared")).ToArray();
        Assert.Single(sharedAll);
        Assert.IsType<TenantRepo<string>>(sharedAll[0]);
    }

    [Fact]
    public async Task Multi_Tenant_Options_Stack_Host_Before_Tenant_Without_Cross_Tenant_Leakage() {
        var services = new ServiceCollection();
        services.AddOptions();
        services.Configure<StackedOptions>(o => o.Entries.Add("host"));
        services.PostConfigure<StackedOptions>(o => o.Entries.Add("host-post"));

        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [
                    s => {
                        s.AddOptions();
                        s.Configure<StackedOptions>(o => o.Entries.Add("alpha-1"));
                        s.AddSingleton(typeof(IConfigureOptions<>), typeof(OpenStackedOptionsSetup<>));
                        s.Configure<StackedOptions>(o => o.Entries.Add("alpha-2"));
                    },
                ],
                [TenantId("beta")] = [
                    s => {
                        s.AddOptions();
                        s.Configure<StackedOptions>(o => o.Entries.Add("beta-1"));
                    },
                ],
            },
        };

        using var root    = RegisterTenants(services, "alpha", "beta").BuildServiceProvider();
        await using var cache   = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));

        await using var leaseA = await factory.CreateServiceProviderAsync(UidFor("alpha"));
        await using var leaseB = await factory.CreateServiceProviderAsync(UidFor("beta"));

        Assert.Equal(["host", "host-post"], root.GetRequiredService<IOptions<StackedOptions>>().Value.Entries);
        Assert.Equal(["host", "alpha-1", "open", "alpha-2", "host-post"], leaseA.Provider.GetRequiredService<IOptions<StackedOptions>>().Value.Entries);
        Assert.Equal(["host", "beta-1", "host-post"], leaseB.Provider.GetRequiredService<IOptions<StackedOptions>>().Value.Entries);

        await using var scopeA = leaseA.Provider.CreateAsyncScope();
        await using var scopeB = leaseB.Provider.CreateAsyncScope();
        Assert.Equal(
            ["host", "alpha-1", "open", "alpha-2", "host-post"],
            scopeA.ServiceProvider.GetRequiredService<IOptionsSnapshot<StackedOptions>>().Value.Entries);
        Assert.Equal(
            ["host", "beta-1", "host-post"],
            scopeB.ServiceProvider.GetRequiredService<IOptionsMonitor<StackedOptions>>().CurrentValue.Entries);
    }

    [Fact]
    public async Task Enumerable_Composition_Deduplicates_Same_Concrete_Type_And_Stacks_Different_Implementations() {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(IRepo<>), typeof(HostRepo<>));
        services.AddSingleton(typeof(IRepo<>), typeof(SharedRepo<>));

        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [
                    s => {
                        s.AddSingleton(typeof(IRepo<>), typeof(SharedRepo<>));
                        s.AddSingleton(typeof(IRepo<>), typeof(TenantRepo<>));
                    },
                ],
            },
        };

        using var root    = RegisterTenants(services, "alpha").BuildServiceProvider();
        await using var cache   = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));

        var repos = lease.Provider.GetServices<IRepo<string>>().ToArray();
        Assert.Equal(3, repos.Length);
        Assert.IsType<HostRepo<string>>(repos[0]);
        var shared = Assert.IsType<SharedRepo<string>>(repos[1]);
        Assert.True(shared.IsTenantOwned(lease.Provider));
        Assert.IsType<TenantRepo<string>>(repos[2]);
    }

    [Fact]
    public async Task UseBearer_And_UseAntiforgery_Isolate_Protectors_And_Options_Across_Tenants() {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAntiforgery();
        services.AddAuthentication().AddBearerToken("tenant-bearer");

        new SchemataTenancyBuilder<SchemataTenant>(services).UseState(state => {
            state.CookiePrefix = state.TenantUid == UidFor("alpha") ? ".a" : ".b";
            state.UseBearer("tenant-bearer", _ => { });
            state.UseAntiforgery(_ => { });
        });

        using var root  = RegisterTenants(services, "alpha", "beta").BuildServiceProvider();
        var       tenancy = root.GetRequiredService<IOptions<SchemataTenancyOptions>>();
        await using var cache = new MemoryCacheTenantProviderCache(tenancy);
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, tenancy);

        await using var leaseA = await factory.CreateServiceProviderAsync(UidFor("alpha"));
        await using var leaseB = await factory.CreateServiceProviderAsync(UidFor("beta"));

        var bearerHost = root.GetRequiredService<IOptionsMonitor<BearerTokenOptions>>().Get("tenant-bearer");
        var bearerA    = leaseA.Provider.GetRequiredService<IOptionsMonitor<BearerTokenOptions>>().Get("tenant-bearer");
        var bearerB    = leaseB.Provider.GetRequiredService<IOptionsMonitor<BearerTokenOptions>>().Get("tenant-bearer");

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "tenant-bearer");
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), "tenant-bearer");
        var protectedAccess  = bearerA.BearerTokenProtector.Protect(ticket);
        var protectedRefresh = bearerA.RefreshTokenProtector.Protect(ticket);

        Assert.Equal("alice", bearerA.BearerTokenProtector.Unprotect(protectedAccess)?.Principal.Identity?.Name);
        Assert.Equal("alice", bearerA.RefreshTokenProtector.Unprotect(protectedRefresh)?.Principal.Identity?.Name);
        Assert.Null(bearerB.BearerTokenProtector.Unprotect(protectedAccess));
        Assert.Null(bearerB.RefreshTokenProtector.Unprotect(protectedRefresh));
        Assert.Null(bearerHost.BearerTokenProtector.Unprotect(protectedAccess));
        Assert.Null(bearerHost.RefreshTokenProtector.Unprotect(protectedRefresh));

        await using var hostScope = root.CreateAsyncScope();
        await using var scopeA = leaseA.Provider.CreateAsyncScope();
        await using var scopeB = leaseB.Provider.CreateAsyncScope();
        var afHost = IssueAntiforgeryCookie(hostScope.ServiceProvider);
        var afA    = IssueAntiforgeryCookie(scopeA.ServiceProvider);
        var afB    = IssueAntiforgeryCookie(scopeB.ServiceProvider);

        Assert.StartsWith(".a" + AntiforgeryOptions.DefaultCookiePrefix, afA, StringComparison.Ordinal);
        Assert.StartsWith(".b" + AntiforgeryOptions.DefaultCookiePrefix, afB, StringComparison.Ordinal);
        Assert.StartsWith(AntiforgeryOptions.DefaultCookiePrefix, afHost, StringComparison.Ordinal);
    }

    private static string IssueAntiforgeryCookie(IServiceProvider services) {
        var context = new DefaultHttpContext { RequestServices = services };
        services.GetRequiredService<IAntiforgery>().GetAndStoreTokens(context);
        return Assert.Single(context.Response.Headers.SetCookie)!;
    }

    [Fact]
    public async Task AnyKey_Open_Generic_Caches_Distinct_Instances_Per_Key_For_Singleton_And_Scoped() {
        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [
                    s => {
                        s.AddKeyedSingleton(typeof(IKeyedAny<>), KeyedService.AnyKey, typeof(AnyKeyImpl<>));
                        s.AddKeyedScoped(typeof(IScopedKeyedAny<>), KeyedService.AnyKey, typeof(ScopedAnyKeyImpl<>));
                    },
                ],
            },
        };

        using var root  = RegisterTenants(new ServiceCollection(), "alpha").BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));

        await using var scope1 = lease.Provider.CreateAsyncScope();
        await using var scope2 = lease.Provider.CreateAsyncScope();

        var keyed1 = (IKeyedServiceProvider)scope1.ServiceProvider;
        var keyed2 = (IKeyedServiceProvider)scope2.ServiceProvider;

        var singletonK1Scope1 = keyed1.GetRequiredKeyedService(typeof(IKeyedAny<int>), "k1");
        var singletonK2Scope1 = keyed1.GetRequiredKeyedService(typeof(IKeyedAny<int>), "k2");
        var singletonK1Scope2 = keyed2.GetRequiredKeyedService(typeof(IKeyedAny<int>), "k1");

        Assert.NotSame(singletonK1Scope1, singletonK2Scope1);
        Assert.Same(singletonK1Scope1, singletonK1Scope2);

        var scopedK1Scope1First  = keyed1.GetRequiredKeyedService(typeof(IScopedKeyedAny<int>), "k1");
        var scopedK1Scope1Second = keyed1.GetRequiredKeyedService(typeof(IScopedKeyedAny<int>), "k1");
        var scopedK2Scope1       = keyed1.GetRequiredKeyedService(typeof(IScopedKeyedAny<int>), "k2");
        var scopedK1Scope2       = keyed2.GetRequiredKeyedService(typeof(IScopedKeyedAny<int>), "k1");

        Assert.Same(scopedK1Scope1First, scopedK1Scope1Second);
        Assert.NotSame(scopedK1Scope1First, scopedK2Scope1);
        Assert.NotSame(scopedK1Scope1First, scopedK1Scope2);
    }

    [Fact]
    public async Task Concurrent_Disposal_During_Closed_Activation_Releases_The_Late_Instance_Once() {
        var gate = new ActivationGate();
        var services = new ServiceCollection().AddSingleton(gate);
        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [s => s.AddTransient<SyncRaceTracked<int>>()],
            },
        };
        using var root = RegisterTenants(services, "alpha").BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions()));
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));
        await using var scope = lease.Provider.CreateAsyncScope();

        var resolution = Task.Run(() => scope.ServiceProvider.GetRequiredService<SyncRaceTracked<int>>());
        try {
            await gate.ScopedEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var cleanup = scope.DisposeAsync().AsTask();
            Assert.False(cleanup.IsCompleted);
            gate.ScopedProceed.TrySetResult();
            await cleanup.WaitAsync(TimeSpan.FromSeconds(10));
        } finally {
            gate.ScopedProceed.TrySetResult();
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(() => resolution);
        Assert.Equal(1, Volatile.Read(ref gate.ScopedDisposedCount));
    }

    [Fact]
    public async Task Concurrent_Disposal_During_Open_Generic_Activation_Disposes_Instance_And_Throws() {
        var gate = new ActivationGate();
        var services = new ServiceCollection();
        services.AddSingleton(gate);

        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [
                    s => {
                        s.AddScoped(typeof(IRaceTracked<>), typeof(SyncRaceTracked<>));
                        s.AddSingleton(typeof(IAsyncRaceTracked<>), typeof(AsyncRaceTracked<>));
                    },
                ],
            },
        };

        using var root    = RegisterTenants(services, "alpha").BuildServiceProvider();
        await using var cache   = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        var       lease   = await factory.CreateServiceProviderAsync(UidFor("alpha"));

        var scope = lease.Provider.CreateAsyncScope();
        var resolveScoped = Task.Run(() => scope.ServiceProvider.GetRequiredService<IRaceTracked<int>>());
        try {
            await gate.ScopedEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var scopeCleanup = scope.DisposeAsync().AsTask();
            gate.ScopedProceed.TrySetResult();
            await scopeCleanup.WaitAsync(TimeSpan.FromSeconds(10));
        } finally {
            gate.ScopedProceed.TrySetResult();
        }

        await Assert.ThrowsAsync<ObjectDisposedException>(() => resolveScoped);
        Assert.Equal(1, Volatile.Read(ref gate.ScopedDisposedCount));
        Assert.Throws<ObjectDisposedException>(() => scope.ServiceProvider.GetService(typeof(IRaceTracked<int>)));

        var resolveSingleton = Task.Run(() => lease.Provider.GetRequiredService<IAsyncRaceTracked<string>>());
        Task providerCleanup;
        try {
            await gate.SingletonEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await lease.DisposeAsync();
            providerCleanup = cache.DisposeAsync().AsTask();
            gate.SingletonProceed.TrySetResult();
            await gate.SingletonDisposing.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => resolveSingleton.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(providerCleanup.IsCompleted);
        } finally {
            gate.SingletonProceed.TrySetResult();
            gate.SingletonCleanup.TrySetResult();
        }
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => providerCleanup.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Same(gate.CleanupFailure, failure);
        await cache.DisposeAsync();
        Assert.Equal(1, Volatile.Read(ref gate.SingletonDisposedCount));
    }

    [Fact]
    public async Task Keyed_Open_Generic_Injects_ServiceKey_And_FromKeyedServices_Without_Leaking_To_Unannotated_Parameters() {
        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [
                    s => {
                        s.AddKeyedSingleton<IDependency, TenantDependency>("dep");
                        s.AddKeyedSingleton(typeof(IServiceKeyConsumer<>), "exact", typeof(ServiceKeyConsumer<>));
                        s.AddKeyedScoped(typeof(IServiceKeyConsumer<>), KeyedService.AnyKey, typeof(ServiceKeyConsumer<>));
                        s.AddKeyedSingleton(typeof(IUnannotatedConsumer<>), "k", typeof(UnannotatedStringConsumer<>));
                    },
                ],
            },
        };

        using var root    = RegisterTenants(new ServiceCollection(), "alpha").BuildServiceProvider();
        await using var cache   = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));

        await using var scope = lease.Provider.CreateAsyncScope();
        var keyed = (IKeyedServiceProvider)scope.ServiceProvider;

        var exact = Assert.IsType<ServiceKeyConsumer<int>>(keyed.GetRequiredKeyedService(typeof(IServiceKeyConsumer<int>), "exact"));
        Assert.Equal("exact", exact.Key);
        Assert.IsType<TenantDependency>(exact.Dependency);

        var any = Assert.IsType<ServiceKeyConsumer<int>>(keyed.GetRequiredKeyedService(typeof(IServiceKeyConsumer<int>), "dynamic"));
        Assert.Equal("dynamic", any.Key);
        Assert.IsType<TenantDependency>(any.Dependency);

        Assert.Throws<InvalidOperationException>(() => keyed.GetRequiredKeyedService(typeof(IUnannotatedConsumer<int>), "k"));
    }

    [Theory]
    [InlineData("configured", "tenant dependency")]
    [InlineData("missing", "ordinary constructor")]
    public async Task Probe_And_Resolve_Inherited_Keys_Even_Without_A_ServiceKey_Parameter(string key, string expected) {
        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [s => {
                    s.AddKeyedScoped(typeof(InheritedConsumer<>), KeyedService.AnyKey);
                    s.AddKeyedSingleton("configured", new InheritedDependency("tenant dependency"));
                    s.AddKeyedSingleton("explicit", new ExplicitDependency());
                }],
            },
        };

        await using var root = RegisterTenants(new ServiceCollection(), "alpha").BuildServiceProvider();
        await using var cache = new MemoryCacheTenantProviderCache(Options.Create(options));
        var factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));
        await using var scope = lease.Provider.CreateAsyncScope();

        Assert.Equal(expected, scope.ServiceProvider.GetRequiredKeyedService<InheritedConsumer<int>>(key).Selected);
    }

    private sealed record InheritedDependency(string Name);

    private sealed class ExplicitDependency;

    private sealed class InheritedConsumer<T>
    {
        public InheritedConsumer() => Selected = "ordinary constructor";

        public InheritedConsumer([FromKeyedServices] InheritedDependency dependency, [FromKeyedServices("explicit")] ExplicitDependency _) =>
            Selected = dependency.Name;

        public string Selected { get; }
    }

    [Fact]
    public async Task Exact_Key_Open_Generic_Takes_Precedence_Over_Later_AnyKey_Registration() {
        var options = new SchemataTenancyOptions {
            TenantOverrides = {
                [TenantId("alpha")] = [
                    s => {
                        s.AddKeyedSingleton(typeof(IRepo<>), "exact", typeof(ExactRepo<>));
                        s.AddKeyedSingleton(typeof(IRepo<>), KeyedService.AnyKey, typeof(AnyRepo<>));
                    },
                ],
            },
        };

        using var root    = RegisterTenants(new ServiceCollection(), "alpha").BuildServiceProvider();
        await using var cache   = new MemoryCacheTenantProviderCache(Options.Create(new SchemataTenancyOptions { ProviderMaxCapacity = 10 }));
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, Options.Create(options));
        await using var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));

        var keyed = (IKeyedServiceProvider)lease.Provider;
        Assert.IsType<ExactRepo<string>>(keyed.GetRequiredKeyedService(typeof(IRepo<string>), "exact"));
        Assert.IsType<AnyRepo<string>>(keyed.GetRequiredKeyedService(typeof(IRepo<string>), "other"));
    }

    [Fact]
    public async Task Disposing_Tenant_Provider_Preserves_Host_Owned_AuthenticationSchemeProvider() {
        var hostSchemeProvider = new TrackingSchemeProvider();
        hostSchemeProvider.AddScheme(new AuthenticationScheme("host-bearer", null, typeof(HostAuthenticationHandler)));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddSingleton<IAuthenticationSchemeProvider>(_ => hostSchemeProvider);

        new SchemataTenancyBuilder<SchemataTenant>(services).UseState(state => {
            state.CookiePrefix = ".a";
            state.UseBearer("tenant-bearer", _ => { });
        });

        using var root    = RegisterTenants(services, "alpha").BuildServiceProvider();
        var       tenancy = root.GetRequiredService<IOptions<SchemataTenancyOptions>>();
        var       cache   = new MemoryCacheTenantProviderCache(tenancy);
        var       factory = new SchemataTenantServiceProviderFactory<SchemataTenant>(root, cache, tenancy);

        var lease = await factory.CreateServiceProviderAsync(UidFor("alpha"));
        await using (var scope = lease.Provider.CreateAsyncScope()) {
            Assert.Same(hostSchemeProvider, scope.ServiceProvider.GetRequiredService<IAuthenticationSchemeProvider>());
        }

        await lease.DisposeAsync();
        await cache.DisposeAsync();

        Assert.False(hostSchemeProvider.Disposed);
        Assert.Equal("host-bearer", (await hostSchemeProvider.GetSchemeAsync("host-bearer"))?.Name);
        root.Dispose();
        Assert.True(hostSchemeProvider.Disposed);
    }

    private static IServiceCollection RegisterTenants(IServiceCollection services, params string[] labels) {
        var manager = new Mock<ITenantManager<SchemataTenant>>();
        foreach (var label in labels) {
            var tenant = new SchemataTenant { Uid = UidFor(label), Timestamp = Guid.NewGuid() };
            manager.Setup(m => m.FindByTenantId(tenant.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(tenant);
        }
        services.AddSingleton(manager.Object);
        return services;
    }

    private static Guid UidFor(string label) {
        Span<byte> bytes = stackalloc byte[16];
        Encoding.ASCII.GetBytes(label.PadRight(16, '-'), bytes);
        return new(bytes);
    }

    private static string TenantId(string label) => UidFor(label).ToString();

    private interface IRepo<T>;

    private sealed class HostRepo<T> : IRepo<T>;

    private sealed class TenantRepo<T> : IRepo<T>;

    private sealed class SharedRepo<T>(IServiceProvider owner) : IRepo<T>
    {
        public bool IsTenantOwned(IServiceProvider composite) => ReferenceEquals(owner, composite);
    }

    private sealed class StructOnlyRepo<T> : IRepo<T>
        where T : struct;

    private interface IConstrainedValidator<T>;

    private sealed class StructOnlyValidator<T> : IConstrainedValidator<T>
        where T : struct;

    private interface ISingletonTracked<T>;

    private sealed class SingletonTracked<T>(List<string> log) : ISingletonTracked<T>, IDisposable
    {
        public void Dispose() => log.Add($"singleton:{typeof(T).Name}");
    }

    private interface IScopedTracked<T>;

    private sealed class ScopedTracked<T>(List<string> log) : IScopedTracked<T>, IDisposable
    {
        public void Dispose() => log.Add($"scoped:{typeof(T).Name}");
    }

    private interface ITransientTracked<T>;

    private sealed class TransientTracked<T>(List<string> log) : ITransientTracked<T>, IDisposable
    {
        public void Dispose() => log.Add($"transient:{typeof(T).Name}");
    }

    private interface IAsyncOnlyTracked<T>;

    private sealed class AsyncOnlyTracked<T>(List<string> log) : IAsyncOnlyTracked<T>, IAsyncDisposable
    {
        public ValueTask DisposeAsync() {
            log.Add($"async-only:{typeof(T).Name}");
            return ValueTask.CompletedTask;
        }
    }

    private interface IHostOnlyDep;

    private sealed class HostOnlyDep : IHostOnlyDep;

    private interface IDependency;

    private sealed class HostDependency : IDependency;

    private sealed class TenantDependency : IDependency;

    private interface IConsumer<T>;

    private sealed class CompositeConsumer<T>(IHostOnlyDep hostOnly, IDependency dependency) : IConsumer<T>
    {
        public IHostOnlyDep HostOnly { get; } = hostOnly;
        public IDependency Dependency { get; } = dependency;
    }

    private interface IKeyedAny<T>;

    private sealed class AnyKeyImpl<T> : IKeyedAny<T>;

    private interface IScopedKeyedAny<T>;

    private sealed class ScopedAnyKeyImpl<T> : IScopedKeyedAny<T>;

    private sealed class ExactRepo<T> : IRepo<T>;

    private sealed class AnyRepo<T> : IRepo<T>;

    private sealed class ActivationGate
    {
        public TaskCompletionSource ScopedEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ScopedProceed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SingletonEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SingletonProceed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SingletonDisposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SingletonCleanup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public InvalidOperationException CleanupFailure { get; } = new("late cleanup failed");
        public int ScopedDisposedCount;
        public int SingletonDisposedCount;
    }

    private interface IRaceTracked<T>;

    private sealed class SyncRaceTracked<T> : IRaceTracked<T>, IDisposable
    {
        private readonly ActivationGate _gate;

        public SyncRaceTracked(ActivationGate gate) {
            _gate = gate;
            gate.ScopedEntered.TrySetResult();
            gate.ScopedProceed.Task.GetAwaiter().GetResult();
        }

        public void Dispose() => Interlocked.Increment(ref _gate.ScopedDisposedCount);
    }

    private interface IAsyncRaceTracked<T>;

    private sealed class AsyncRaceTracked<T> : IAsyncRaceTracked<T>, IAsyncDisposable
    {
        private readonly ActivationGate _gate;

        public AsyncRaceTracked(ActivationGate gate) {
            _gate = gate;
            gate.SingletonEntered.TrySetResult();
            gate.SingletonProceed.Task.GetAwaiter().GetResult();
        }

        public async ValueTask DisposeAsync() {
            Interlocked.Increment(ref _gate.SingletonDisposedCount);
            _gate.SingletonDisposing.SetResult();
            await _gate.SingletonCleanup.Task;
            throw _gate.CleanupFailure;
        }
    }

    private interface IServiceKeyConsumer<T>;

    private sealed class ServiceKeyConsumer<T>(
        [ServiceKey] string key,
        [FromKeyedServices("dep")] IDependency dependency
    ) : IServiceKeyConsumer<T>
    {
        public string Key { get; } = key;
        public IDependency Dependency { get; } = dependency;
    }

    private interface IUnannotatedConsumer<T>;

    private sealed class UnannotatedStringConsumer<T>(
        string notKey,
        [ServiceKey] string key
    ) : IUnannotatedConsumer<T>
    {
        public string NotKey { get; } = notKey;
        public string Key { get; } = key;
    }

    private sealed class TrackingSchemeProvider()
        : AuthenticationSchemeProvider(Options.Create(new AuthenticationOptions())), IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class HostAuthenticationHandler : IAuthenticationHandler
    {
        public Task InitializeAsync(AuthenticationScheme scheme, HttpContext context) => Task.CompletedTask;

        public Task<AuthenticateResult> AuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());

        public Task ChallengeAsync(AuthenticationProperties? properties) => Task.CompletedTask;

        public Task ForbidAsync(AuthenticationProperties? properties) => Task.CompletedTask;
    }

    private sealed class StackedOptions
    {
        public List<string> Entries { get; } = [];
    }

    private sealed class OpenStackedOptionsSetup<TOptions> : IConfigureOptions<TOptions>
        where TOptions : class
    {
        public void Configure(TOptions options) {
            if (options is StackedOptions stacked) {
                stacked.Entries.Add("open");
            }
        }
    }
}
