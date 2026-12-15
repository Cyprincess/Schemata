using Microsoft.AspNetCore.Builder;
using Schemata.Quota.Http.Controllers;

namespace Microsoft.Extensions.DependencyInjection;

public static class QuotaHttpServiceCollectionExtensions
{
    public static IServiceCollection AddSchemataQuotaHttp(this IServiceCollection services) {
        services.AddSchemataApplicationPart<QuotaController>();
        return services;
    }
}
