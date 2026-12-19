#nullable enable

using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using Schemata.Quota.Skeleton;

namespace Schemata.Quota.Foundation.Runtime;

internal sealed class QuotaPolicyAdmission(IServiceProvider services)
{
    internal static (string Name, int Version, QuotaMetric Metric) Key(QuotaMetric metric, QuotaPolicy policy) =>
        (policy.Name, policy.Version, metric);

    internal void RequireAllowed(IReadOnlyList<QuotaCharge> charges) {
        if (charges is null) throw new InvalidArgumentException();
        foreach (var charge in charges) {
            if (charge?.Policy is not { } policy) throw new InvalidArgumentException();
            if (services.GetKeyedService<QuotaPolicy>(Key(charge.Metric, policy)) != policy) {
                throw new PermissionDeniedException();
            }
        }
    }
}
