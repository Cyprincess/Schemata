using Microsoft.AspNetCore.Builder;
using Schemata.Push.Http.Controllers;
using Schemata.Push.Http.Linking;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Transport.Http.Linking;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Extension methods registering the Push HTTP control endpoints.</summary>
public static class PushHttpServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the Push subscription and send controller. Configure dispatcher security separately
    ///     on the Push builder.
    /// </summary>
    public static IServiceCollection AddSchemataPushHttp(this IServiceCollection services) {
        services.AddSchemataApplicationPart<PushController>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ILinkRouteProvider, PushLinkRouteProvider>());

        return services;
    }
}
