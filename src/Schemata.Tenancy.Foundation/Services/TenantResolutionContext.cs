using System;

namespace Schemata.Tenancy.Foundation.Services;

internal sealed class TenantResolutionContext(TenantCompositeServiceProvider root)
{
    internal IServiceProvider Services { get; set; } = root;
    internal TenantDisposal Disposal { get; set; } = root.Disposal;

    internal object Activate(Type implementation, object? key) => root.OpenGenerics.CreateInstance(Services, implementation, key);
}
