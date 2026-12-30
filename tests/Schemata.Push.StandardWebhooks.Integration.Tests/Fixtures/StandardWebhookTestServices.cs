using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Push.StandardWebhooks.Features;

namespace Schemata.Push.StandardWebhooks.Integration.Tests.Fixtures;

internal static class StandardWebhookTestServices
{
    internal static IServiceCollection AddStandardWebhookSigning(this IServiceCollection services) {
        var configuration = new ConfigurationBuilder().Build();
        new StandardWebhooksFeature().ConfigureServices(services, new(), new(), configuration, null!);
        new SymmetricSigningFeature().ConfigureServices(services, new(), new(), configuration, null!);
        return services;
    }
}
