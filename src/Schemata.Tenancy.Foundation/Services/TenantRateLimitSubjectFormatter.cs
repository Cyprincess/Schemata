using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;
using Schemata.Tenancy.Skeleton.Tenancy;

namespace Schemata.Tenancy.Foundation.Services;

internal sealed class TenantRateLimitSubjectFormatter : IRateLimitSubjectFormatter
{
    public int Order => 0;

    public string Format(HttpContext context, string subject) =>
        context.RequestServices.GetRequiredService<TenantIdentity>().Uid is { } uid
            ? $"tenants/{uid:D}/{subject}"
            : subject;
}
