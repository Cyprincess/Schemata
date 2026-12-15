using System;

namespace Schemata.Tenancy.Foundation.Services;

internal sealed class TenantResolutionContext(IServiceProvider services, TenantDisposal disposal)
{
    internal IServiceProvider Services { get; set; } = services;
    internal TenantDisposal Disposal { get; set; } = disposal;
}
