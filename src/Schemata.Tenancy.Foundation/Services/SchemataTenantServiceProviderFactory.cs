using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Tenancy.Foundation.Middlewares;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;

namespace Schemata.Tenancy.Foundation.Services;

/// <summary>
///     Acquires version-keyed tenant providers after an authoritative lookup in a fresh host scope.
/// </summary>
/// <typeparam name="TTenant">The tenant entity type.</typeparam>
/// <remarks>
///     <para>
///         Tenant registrations retain Singleton, Scoped or Transient lifetime across both closed
///         and open-generic service descriptors. Tenant singleton dependencies resolve through the
///         root composite; scoped and transient dependencies resolve through their paired
///         tenant/host scope.
///     </para>
///     <para>
///         Overrides win for tenant-side top-level resolution. Host service constructors resolve
///         from the host container, so their dependencies are not tenant-overridable.
///         Host singletons resolve TenantIdentity from the final invocation provider at call time.
///         <see cref="ITenantContextAccessor{TTenant}.GetBaseServiceProviderAsync" /> returns the
///         host root provider.
///     </para>
///     <para>
///         Keyed services resolve from tenant overrides before the host root. A keyed
///         <see cref="IEnumerable{T}" /> resolves the tenant collection when it contains a matching
///         key and otherwise resolves the host collection. Non-keyed <see cref="IEnumerable{T}" />
///         resolution keeps host-first concatenation with tenant additions after it, except that
///         a concrete implementation type resolved from both providers keeps only the tenant
///         instance and the options families <c>IConfigureOptions&lt;&gt;</c> /
///         <c>IPostConfigureOptions&lt;&gt;</c> / <c>IValidateOptions&lt;&gt;</c> always compose.
///     </para>
/// </remarks>
public class SchemataTenantServiceProviderFactory<TTenant> : ITenantServiceProviderFactory<TTenant>
    where TTenant : SchemataTenant
{
    private readonly ITenantProviderCache   _cache;
    private readonly SchemataTenancyOptions _options;
    private readonly IServiceProvider       _root;

    /// <summary>Creates a factory that builds and caches tenant-specific service providers.</summary>
    public SchemataTenantServiceProviderFactory(
        IServiceProvider                 root,
        ITenantProviderCache             cache,
        IOptions<SchemataTenancyOptions> options
    ) {
        _root    = root;
        _cache   = cache;
        _options = options.Value;
    }

    #region ITenantServiceProviderFactory<TTenant> Members

    public async ValueTask<ITenantProviderLease> CreateServiceProviderAsync(Guid identifier, CancellationToken ct = default) {
        var httpContext     = _root.GetService<IHttpContextAccessor>()?.HttpContext;
        var requestServices = httpContext?.Features.Get<ITenantRequestBinding>()?.Original
                           ?? httpContext?.RequestServices;
        var requestManager  = requestServices?.GetService<ITenantManager<TTenant>>();

        var snapshots = _root.GetService<TenantSnapshotStore<TTenant>>();
        while (true) {
            ct.ThrowIfCancellationRequested();
            var generation = snapshots?.CaptureVersion() ?? 0;
            TTenant? tenant;
            if (requestManager is not null) {
                tenant = await requestManager.FindByTenantId(identifier, ct);
            } else {
                await using var bootstrap = _root.CreateAsyncScope();
                var manager = bootstrap.ServiceProvider.GetRequiredService<ITenantManager<TTenant>>();
                tenant = await manager.FindByTenantId(identifier, ct);
            }

            bool IsCurrent() => snapshots?.IsInvalidatedSince(identifier, null, generation) != true;
            if (!IsCurrent()) continue;
            if (tenant is null) throw new TenantResolveException();

            var id = tenant.Uid.ToString();
            try {
                return await _cache.LeaseVersionAsync(id, tenant.Timestamp, () => Build(id, tenant), ct,
                    snapshots is not null ? IsCurrent : null);
            } catch (TenantProviderInvalidatedException) {
                // The catalog owns snapshot selection; retrying the old closure would republish it.
            }
        }
    }

    #endregion

    private IServiceProvider Build(string id, TTenant tenant) {
        IServiceCollection overrides = new ServiceCollection();

        overrides.AddSingleton(tenant);
        overrides.AddScoped(typeof(TenantIdentity), _ => new TenantIdentity(tenant.Uid));
        overrides.AddSingleton<ITenantContextAccessor<TTenant>>(_ => new TenantBoundContextAccessor<TTenant>(_root, tenant));

        if (_options.TenantOverrides.TryGetValue(id, out var tenantOverrides)) {
            foreach (var apply in tenantOverrides) {
                apply(overrides);
            }
        }

        foreach (var apply in _options.DynamicOverrides) {
            apply(id, overrides, _root);
        }

        TenantCompositeServiceProvider? composite = null;
        var closedServices = new TenantClosedServices();
        var (closed, openGenerics) = PartitionAndWrapOverrides(id, overrides, closedServices);
        closed.AddScoped(_ => {
            var provider = composite
                ?? throw new InvalidOperationException($"Tenant '{id}' resolved its overrides before the tenant provider was built.");
            return new TenantResolutionContext(provider);
        });

        var container = closed.BuildServiceProvider();
        composite = new(container, _root, openGenerics, closedServices);
        return composite;
    }

    private static (IServiceCollection Closed, TenantOpenGenericRegistry OpenGenerics) PartitionAndWrapOverrides(
        string               id,
        IServiceCollection   overrides,
        TenantClosedServices closedServices
    ) {
        IServiceCollection closed = new ServiceCollection();
        var openEntries  = new List<OpenGenericEntry>();
        var closedOrders = new Dictionary<Type, List<int>>();
        var keyedOrders  = new Dictionary<(Type ServiceType, object ServiceKey), List<int>>();

        for (var i = 0; i < overrides.Count; i++) {
            var descriptor = overrides[i];
            var implType = descriptor.IsKeyedService
                ? descriptor.KeyedImplementationType
                : descriptor.ImplementationType;

            if (descriptor.ServiceType.IsGenericTypeDefinition) {
                if (implType is null
                 || !implType.IsGenericTypeDefinition
                 || implType.IsAbstract
                 || implType.IsInterface
                 || implType.GetGenericArguments().Length != descriptor.ServiceType.GetGenericArguments().Length) {
                    throw new InvalidOperationException(
                        $"Tenant override for '{id}' registered invalid open-generic service '{descriptor.ServiceType}'.");
                }

                openEntries.Add(new(i, descriptor, implType));
                continue;
            }

            if (descriptor.ServiceType.ContainsGenericParameters || implType?.ContainsGenericParameters == true) {
                throw new InvalidOperationException(
                    $"Tenant override for '{id}' registered open-generic service '{descriptor.ServiceType}' with unsupported generic parameters.");
            }

            if (descriptor.IsKeyedService) {
                if (descriptor.ServiceKey is { } key) {
                    if (!keyedOrders.TryGetValue((descriptor.ServiceType, key), out var list)) {
                        list = [];
                        keyedOrders[(descriptor.ServiceType, key)] = list;
                    }
                    list.Add(i);
                }
            } else {
                if (!closedOrders.TryGetValue(descriptor.ServiceType, out var list)) {
                    list = [];
                    closedOrders[descriptor.ServiceType] = list;
                }
                list.Add(i);
            }

            closed.Add(closedServices.Wrap(descriptor));
        }

        return (closed, new TenantOpenGenericRegistry(openEntries, closedOrders, keyedOrders));
    }
}
