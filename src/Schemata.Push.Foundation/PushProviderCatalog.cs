using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Common;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Foundation;

internal sealed class PushProviderCatalog
{
    private readonly Dictionary<string, int> _transportCounts;

    public PushProviderCatalog(IServiceCollection registrations, Type subscriptionType) {
        var names = ImmutableArray.CreateBuilder<string>();
        _transportCounts = new(StringComparer.Ordinal);
        foreach (var descriptor in registrations) {
            if (descriptor.ServiceType != typeof(IPushTransport) || descriptor.ServiceKey is not string provider) continue;
            var count = _transportCounts.GetValueOrDefault(provider);
            if (count == 0) names.Add(provider);
            _transportCounts[provider] = count + 1;
        }
        Names = names.ToImmutable();
        SubscriptionNames = ResourceNameDescriptor.ForType(subscriptionType);
    }

    public ImmutableArray<string> Names { get; }

    public ResourceNameDescriptor SubscriptionNames { get; }

    public int CountTransports(string provider) => _transportCounts.GetValueOrDefault(provider);

    public static IPushTargetResolver? GetResolver(IServiceProvider services, string provider, PushTarget? target) =>
        target is CustomTarget custom
            ? services.GetRequiredKeyedService<IPushTargetResolver>((provider, custom.CustomKind))
            : null;
}
