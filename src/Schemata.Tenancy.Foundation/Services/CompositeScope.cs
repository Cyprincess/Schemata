using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Tenancy.Skeleton;

namespace Schemata.Tenancy.Foundation.Services;

/// <summary>
///     Pairs tenant and host dependency scopes; explicit tenant registrations resolve first.
/// </summary>
internal sealed class CompositeScope :
    IServiceScope,
    IServiceProvider,
    IServiceScopeFactory,
    IKeyedServiceProvider,
    IServiceProviderIsService,
    IServiceProviderIsKeyedService,
    IAsyncDisposable
{
    private readonly TenantCompositeServiceProvider _composite;
    private readonly IServiceScope                  _hostScope;
    private readonly IServiceScope                  _tenantScope;
    private readonly ITenantProviderLease?          _lease;
    private readonly ConcurrentDictionary<(ServiceDescriptor, Type, object?), Lazy<object>> _scoped = new();
    private readonly TenantDisposal                 _disposal = new();

    /// <summary>Initializes a composite scope over tenant overrides and a host scope.</summary>
    /// <param name="composite">The composed provider that owns the tenant overrides.</param>
    /// <param name="hostScope">The host scope backing the composite with host services.</param>
    public CompositeScope(TenantCompositeServiceProvider composite, IServiceScope hostScope) {
        _composite   = composite;
        _hostScope   = hostScope;
        _tenantScope = composite.Overrides.CreateScope();
        try {
            var resolution = _tenantScope.ServiceProvider.GetRequiredService<TenantResolutionContext>();
            resolution.Services = this;
            resolution.Disposal = _disposal;
            _lease = composite.LeaseSource?.Invoke();
        } catch {
            // No user services can be activated until construction returns.
            _tenantScope.Dispose();
            throw;
        }
    }

    #region IServiceProvider Members

    public object? GetService(Type serviceType) {
        _disposal.ThrowIfDisposed();
        if (IsCompositeService(serviceType)) {
            return this;
        }

        if (TenantCompositeServiceProvider.IsEnumerableService(serviceType, out var elementType)) {
            return TenantCompositeServiceProvider.ComposeEnumerable(
                serviceType, elementType, _hostScope.ServiceProvider, _tenantScope.ServiceProvider, _composite, this, null);
        }

        var resolved = _composite.ClosedServices.Resolve(_tenantScope.ServiceProvider, serviceType, null)
            ?? _composite.OpenGenerics.ResolveSingle(serviceType, null, _composite, this);
        if (resolved is not null) {
            return resolved;
        }

        var hostService = _hostScope.ServiceProvider.GetService(serviceType);
        if (hostService is not null && _composite.TryRebind(serviceType, hostService, this, out var rebound)) {
            return rebound;
        }

        return hostService;
    }

    #endregion

    #region IServiceScopeFactory Members

    public IServiceScope CreateScope() { return _composite.CreateScope(); }

    #endregion

    #region IKeyedServiceProvider Members

    public object? GetKeyedService(Type serviceType, object? serviceKey) {
        _disposal.ThrowIfDisposed();
        if (serviceKey is null) {
            return GetService(serviceType);
        }

        if (TenantCompositeServiceProvider.IsEnumerableService(serviceType, out var elementType)) {
            return TenantCompositeServiceProvider.ComposeEnumerable(
                serviceType, elementType, _hostScope.ServiceProvider, _tenantScope.ServiceProvider, _composite, this, serviceKey);
        }

        var fromTenant = _composite.ClosedServices.Resolve(_tenantScope.ServiceProvider, serviceType, serviceKey);
        if (fromTenant is not null) {
            return fromTenant;
        }

        var fromOpen = _composite.OpenGenerics.ResolveSingle(serviceType, serviceKey, _composite, this);
        if (fromOpen is not null) {
            return fromOpen;
        }

        return _hostScope.ServiceProvider is IKeyedServiceProvider keyedHost
            ? keyedHost.GetKeyedService(serviceType, serviceKey)
            : null;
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

        return _composite.ClosedServices.IsService(_tenantScope.ServiceProvider, serviceType, null)
            || _composite.OpenGenerics.HasMatch(serviceType, null)
            || TenantCompositeServiceProvider.GetServiceProbe(_hostScope.ServiceProvider)?.IsService(serviceType) == true;
    }

    #endregion

    #region IServiceProviderIsKeyedService Members

    public bool IsKeyedService(Type serviceType, object? serviceKey) {
        if (serviceKey is null) {
            return IsService(serviceType);
        }

        return _composite.ClosedServices.IsService(_tenantScope.ServiceProvider, serviceType, serviceKey)
            || _composite.OpenGenerics.HasMatch(serviceType, serviceKey)
            || TenantCompositeServiceProvider.GetKeyedServiceProbe(_hostScope.ServiceProvider)?.IsKeyedService(serviceType, serviceKey) == true;
    }

    #endregion

    #region IServiceScope Members

    public IServiceProvider ServiceProvider => this;

    public void Dispose() {
        if (_disposal.IsDisposed) return;
        if (_disposal.RequiresAsync) throw new InvalidOperationException("Tenant scopes require DisposeAsync.");
        if (!_disposal.TryBegin(out var drained)) return;
        if (!drained.IsCompletedSuccessfully) {
            throw new InvalidOperationException("Tenant scopes require DisposeAsync while activations are in flight.");
        }

        var failures = _disposal.DisposeCaptured();
        try { _tenantScope.Dispose(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        try { _hostScope.Dispose(); }
        catch (Exception error) { (failures ??= []).Add(error); }
        try { _lease?.Dispose(); }
        catch (Exception error) { (failures ??= []).Add(error); }

        TenantDisposal.ThrowFailures(failures);
    }

    public async ValueTask DisposeAsync() {
        if (!_disposal.TryBegin(out var drained)) return;

        var failures = await _disposal.DisposeCapturedAsync(drained);

        try {
            if (_tenantScope is IAsyncDisposable tenant) await tenant.DisposeAsync();
            else _tenantScope.Dispose();
        } catch (Exception error) { (failures ??= []).Add(error); }
        try {
            if (_hostScope is IAsyncDisposable host) await host.DisposeAsync();
            else _hostScope.Dispose();
        } catch (Exception error) { (failures ??= []).Add(error); }
        try {
            if (_lease is not null) await _lease.DisposeAsync();
        } catch (Exception error) { (failures ??= []).Add(error); }
        TenantDisposal.ThrowFailures(failures);
    }

    #endregion

    internal object GetOrCreateScoped(
        ServiceDescriptor descriptor,
        Type              closedServiceType,
        Type              closedImpl,
        object?           serviceKey
    ) {
        _disposal.ThrowIfDisposed();

        var key = (descriptor, closedServiceType, serviceKey);
        var lazy = _scoped.GetOrAdd(
            key,
            _ => new Lazy<object>(
                () => CreateTransient(closedImpl, serviceKey),
                LazyThreadSafetyMode.ExecutionAndPublication));

        try {
            return lazy.Value;
        } catch {
            _scoped.TryRemove(new KeyValuePair<(ServiceDescriptor, Type, object?), Lazy<object>>(key, lazy));
            throw;
        }
    }

    internal object CreateTransient(Type closedImpl, object? serviceKey) {
        return _disposal.Activate(() => _composite.OpenGenerics.CreateInstance(this, closedImpl, serviceKey));
    }

    private static bool IsCompositeService(Type serviceType) {
        return serviceType == typeof(IServiceProvider)
            || serviceType == typeof(IServiceScope)
            || serviceType == typeof(IServiceScopeFactory)
            || serviceType == typeof(IKeyedServiceProvider)
            || serviceType == typeof(IServiceProviderIsService)
            || serviceType == typeof(IServiceProviderIsKeyedService);
    }
}
