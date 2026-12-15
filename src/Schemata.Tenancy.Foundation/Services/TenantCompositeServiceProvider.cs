using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Tenancy.Skeleton;

namespace Schemata.Tenancy.Foundation.Services;

/// <summary>
///     <see cref="IServiceProvider" /> that resolves services from a tenant-specific
///     container first, falling back to the host root provider.
///     <see cref="IServiceScopeFactory" /> creates composite scopes pairing tenant and host
///     scopes while tenant singletons stay pinned to the cached per-tenant container.
/// </summary>
internal sealed class TenantCompositeServiceProvider :
    IServiceProvider,
    IServiceScopeFactory,
    IKeyedServiceProvider,
    IServiceProviderIsService,
    IServiceProviderIsKeyedService,
    ILeaseAwareServiceProvider,
    IAsyncDisposable
{
    private readonly ServiceProvider           _overrides;
    private readonly IServiceProvider          _root;
    private readonly TenantOpenGenericRegistry _openGenerics;
    private readonly ITenantServiceRebinder[]  _rebinders;
    internal TenantClosedServices ClosedServices { get; }
    internal TenantDisposal Disposal { get; } = new();
    private readonly ConcurrentDictionary<(ServiceDescriptor, Type, object?), Lazy<object>> _singletons = new();
    private readonly ConcurrentDictionary<(ServiceDescriptor, Type, object?), Lazy<object>> _rootScoped = new();

    /// <summary>
    ///     Attached by the provider cache once the entry owning this provider is committed.
    ///     Invoking it leases that exact entry again, so every nested scope pins the provider
    ///     independently and parent disposal cannot revoke child usability.
    /// </summary>
    public Func<ITenantProviderLease?>? LeaseSource { get; set; }

    /// <summary>Initializes a provider that resolves tenant overrides before host services.</summary>
    public TenantCompositeServiceProvider(
        ServiceProvider           overrides,
        IServiceProvider          root,
        TenantOpenGenericRegistry openGenerics,
        TenantClosedServices      closedServices
    ) {
        _overrides    = overrides;
        _root         = root;
        _openGenerics = openGenerics;
        ClosedServices = closedServices;
        _rebinders    = root.GetServices<ITenantServiceRebinder>().ToArray();
    }

    /// <summary>Gets the tenant override provider.</summary>
    internal ServiceProvider Overrides => _overrides;

    /// <summary>Gets the host root provider.</summary>
    internal IServiceProvider Root => _root;

    /// <summary>Gets the tenant open-generic registry.</summary>
    internal TenantOpenGenericRegistry OpenGenerics => _openGenerics;

    public async ValueTask DisposeAsync() {
        if (!Disposal.TryBegin(out var disposables)) {
            return;
        }

        var failures = await TenantDisposal.DisposeAsync(disposables);
        try {
            await _overrides.DisposeAsync();
        } catch (Exception error) {
            (failures ??= []).Add(error);
        }

        TenantDisposal.ThrowFailures(failures);
    }

    #region IServiceProvider Members

    public object? GetService(Type serviceType) {
        Disposal.ThrowIfDisposed();
        if (IsCompositeService(serviceType)) {
            return this;
        }

        if (IsEnumerableService(serviceType, out var elementType)) {
            return ComposeEnumerable(serviceType, elementType, _root, _overrides, this, null, null);
        }

        var resolved = ClosedServices.Resolve(_overrides, serviceType, null)
            ?? _openGenerics.ResolveSingle(serviceType, null, this, null);
        if (resolved is not null) {
            return resolved;
        }

        var hostService = _root.GetService(serviceType);
        if (hostService is not null && TryRebind(serviceType, hostService, this, out var rebound)) {
            return rebound;
        }

        return hostService;
    }

    #endregion

    #region IServiceScopeFactory Members

    public IServiceScope CreateScope() {
        Disposal.ThrowIfDisposed();
        var hostFactory = _root.GetRequiredService<IServiceScopeFactory>();
        var host = hostFactory.CreateScope();
        try {
            var lease = LeaseSource?.Invoke();
            try { return new CompositeScope(this, host, lease); }
            catch { lease?.Dispose(); throw; }
        } catch { host.Dispose(); throw; }
    }

    #endregion

    #region IKeyedServiceProvider Members

    public object? GetKeyedService(Type serviceType, object? serviceKey) {
        Disposal.ThrowIfDisposed();
        if (serviceKey is null) {
            return GetService(serviceType);
        }

        if (IsEnumerableService(serviceType, out var elementType)) {
            return ComposeEnumerable(serviceType, elementType, _root, _overrides, this, null, serviceKey);
        }

        return ClosedServices.Resolve(_overrides, serviceType, serviceKey)
            ?? _openGenerics.ResolveSingle(serviceType, serviceKey, this, null)
            ?? (_root is IKeyedServiceProvider keyedRoot ? keyedRoot.GetKeyedService(serviceType, serviceKey) : null);
    }

    public object GetRequiredKeyedService(Type serviceType, object? serviceKey) {
        return GetKeyedService(serviceType, serviceKey)
            ?? throw new InvalidOperationException($"No service for type '{serviceType}' has been registered.");
    }

    #endregion

    #region IServiceProviderIsService Members

    public bool IsService(Type serviceType) {
        if (IsCompositeService(serviceType)) {
            return true;
        }

        return ClosedServices.IsService(_overrides, serviceType, null)
            || _openGenerics.HasMatch(serviceType, null)
            || GetServiceProbe(_root)?.IsService(serviceType) == true;
    }

    #endregion

    #region IServiceProviderIsKeyedService Members

    public bool IsKeyedService(Type serviceType, object? serviceKey) {
        if (serviceKey is null) {
            return IsService(serviceType);
        }

        return ClosedServices.IsService(_overrides, serviceType, serviceKey)
            || _openGenerics.HasMatch(serviceType, serviceKey)
            || GetKeyedServiceProbe(_root)?.IsKeyedService(serviceType, serviceKey) == true;
    }

    #endregion

    internal object GetOrCreateSingleton(
        ServiceDescriptor descriptor,
        Type              closedServiceType,
        Type              closedImpl,
        object?           serviceKey
    ) {
        return GetOrCreateCached(_singletons, descriptor, closedServiceType, closedImpl, serviceKey);
    }

    internal object GetOrCreateRootScoped(
        ServiceDescriptor descriptor,
        Type              closedServiceType,
        Type              closedImpl,
        object?           serviceKey
    ) {
        return GetOrCreateCached(_rootScoped, descriptor, closedServiceType, closedImpl, serviceKey);
    }

    internal object CreateTransient(Type closedImpl, object? serviceKey) {
        Disposal.ThrowIfDisposed();
        var instance = _openGenerics.CreateInstance(this, closedImpl, serviceKey);
        Disposal.Capture(instance);
        return instance;
    }

    private object GetOrCreateCached(
        ConcurrentDictionary<(ServiceDescriptor, Type, object?), Lazy<object>> cache,
        ServiceDescriptor                                                      descriptor,
        Type                                                                   closedServiceType,
        Type                                                                   closedImpl,
        object?                                                                serviceKey
    ) {
        Disposal.ThrowIfDisposed();
        var key = (descriptor, closedServiceType, serviceKey);
        var lazy = cache.GetOrAdd(
            key,
            _ => new Lazy<object>(
                () => {
                    Disposal.ThrowIfDisposed();
                    var created = _openGenerics.CreateInstance(this, closedImpl, serviceKey);
                    Disposal.Capture(created);
                    return created;
                },
                LazyThreadSafetyMode.ExecutionAndPublication));

        try {
            return lazy.Value;
        } catch {
            cache.TryRemove(new KeyValuePair<(ServiceDescriptor, Type, object?), Lazy<object>>(key, lazy));
            throw;
        }
    }

    internal bool TryRebind(
        Type                            serviceType,
        object                          hostInstance,
        IServiceProvider                tenantScope,
        [NotNullWhen(true)] out object? rebound
    ) {
        foreach (var rebinder in _rebinders) {
            if (rebinder.TryRebind(serviceType, hostInstance, tenantScope, out var candidate) && candidate is not null) {
                rebound = candidate;
                return true;
            }
        }

        rebound = null;
        return false;
    }

    /// <summary>
    ///     Concatenates an <see cref="IEnumerable{T}" /> resolved from <paramref name="host" /> with
    ///     closed and open-generic registrations from the tenant provider, preserving host-first
    ///     concatenation and registration order on the tenant side. Concrete types resolved from
    ///     both providers keep only the tenant instance, while <c>IConfigureOptions&lt;&gt;</c>,
    ///     <c>IPostConfigureOptions&lt;&gt;</c>, and <c>IValidateOptions&lt;&gt;</c> compose all
    ///     instances.
    /// </summary>
    internal static object? ComposeEnumerable(
        Type                           enumerableType,
        Type                           elementType,
        IServiceProvider               host,
        IServiceProvider               closedTenant,
        TenantCompositeServiceProvider composite,
        CompositeScope?                scope,
        object?                        serviceKey
    ) {
        var closedItems = new List<object?>();
        composite.ClosedServices.AppendEnumerable(closedTenant, enumerableType, elementType, serviceKey, closedItems);

        var openItems = composite._openGenerics.ResolveAll(elementType, serviceKey, composite, scope);
        var tenantItems = MergeTenantItems(elementType, serviceKey, composite._openGenerics, closedItems, openItems);

        if (serviceKey is not null) {
            if (tenantItems.Count > 0) {
                var keyedArray = Array.CreateInstance(elementType, tenantItems.Count);
                for (var i = 0; i < tenantItems.Count; i++) {
                    keyedArray.SetValue(tenantItems[i], i);
                }
                return keyedArray;
            }

            return host is IKeyedServiceProvider keyedHost
                ? keyedHost.GetKeyedService(enumerableType, serviceKey)
                : null;
        }

        var composes    = ComposesPerInstance(elementType);
        var tenantTypes = new HashSet<Type>();
        foreach (var item in tenantItems) {
            if (item is not null) {
                tenantTypes.Add(item.GetType());
            }
        }

        var items = new List<object?>();
        if (host.GetService(enumerableType) is IEnumerable fromHost) {
            var tenantProvider = (IServiceProvider?)scope ?? composite;
            foreach (var item in fromHost) {
                var effective = item is not null && composite.TryRebind(elementType, item, tenantProvider, out var rebound)
                    ? rebound
                    : item;
                if (composes || effective is null || !tenantTypes.Contains(effective.GetType())) {
                    items.Add(effective);
                }
            }
        }

        items.AddRange(tenantItems);

        var array = Array.CreateInstance(elementType, items.Count);
        for (var i = 0; i < items.Count; i++) {
            array.SetValue(items[i], i);
        }

        return array;
    }

    private static List<object?> MergeTenantItems(
        Type                                          elementType,
        object?                                       serviceKey,
        TenantOpenGenericRegistry                     registry,
        List<object?>                                 closedItems,
        IReadOnlyList<(int Order, object Instance)>   openItems
    ) {
        if (openItems.Count == 0) {
            return closedItems;
        }

        if (closedItems.Count == 0) {
            var onlyOpen = new List<object?>(openItems.Count);
            foreach (var item in openItems) {
                onlyOpen.Add(item.Instance);
            }
            return onlyOpen;
        }

        if (!registry.TryGetClosedOrders(elementType, serviceKey, out var closedOrders)
         || closedOrders.Count != closedItems.Count) {
            var combined = new List<object?>(closedItems.Count + openItems.Count);
            combined.AddRange(closedItems);
            foreach (var item in openItems) {
                combined.Add(item.Instance);
            }
            return combined;
        }

        var merged = new List<object?>(closedItems.Count + openItems.Count);
        var ci = 0;
        var oi = 0;
        while (ci < closedItems.Count && oi < openItems.Count) {
            if (closedOrders[ci] <= openItems[oi].Order) {
                merged.Add(closedItems[ci++]);
            } else {
                merged.Add(openItems[oi++].Instance);
            }
        }

        while (ci < closedItems.Count) {
            merged.Add(closedItems[ci++]);
        }

        while (oi < openItems.Count) {
            merged.Add(openItems[oi++].Instance);
        }

        return merged;
    }

    private static bool ComposesPerInstance(Type elementType) {
        if (!elementType.IsGenericType) {
            return false;
        }

        var definition = elementType.GetGenericTypeDefinition();
        return definition == typeof(IConfigureOptions<>)
            || definition == typeof(IPostConfigureOptions<>)
            || definition == typeof(IValidateOptions<>);
    }

    internal static bool IsEnumerableService(Type serviceType, [NotNullWhen(true)] out Type? elementType) {
        if (serviceType.IsGenericType && serviceType.GetGenericTypeDefinition() == typeof(IEnumerable<>)) {
            elementType = serviceType.GetGenericArguments()[0];
            return true;
        }

        elementType = null;
        return false;
    }

    internal static IServiceProviderIsService? GetServiceProbe(IServiceProvider provider) {
        if (provider is IServiceProviderIsService probe) {
            return probe;
        }

        return provider.GetService(typeof(IServiceProviderIsService)) is IServiceProviderIsService resolved
            ? resolved
            : null;
    }

    internal static IServiceProviderIsKeyedService? GetKeyedServiceProbe(IServiceProvider provider) {
        if (provider is IServiceProviderIsKeyedService probe) {
            return probe;
        }

        return provider.GetService(typeof(IServiceProviderIsKeyedService)) is IServiceProviderIsKeyedService resolved
            ? resolved
            : null;
    }

    private static bool IsCompositeService(Type serviceType) {
        return serviceType == typeof(IServiceProvider)
            || serviceType == typeof(IServiceScopeFactory)
            || serviceType == typeof(IKeyedServiceProvider)
            || serviceType == typeof(IServiceProviderIsService)
            || serviceType == typeof(IServiceProviderIsKeyedService);
    }
}
