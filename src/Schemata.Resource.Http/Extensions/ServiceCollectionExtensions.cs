using System.Linq;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Schemata.Core.Building;
using Schemata.Core.Linking;
using Schemata.Resource.Http;
using Schemata.Resource.Http.Linking;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
///     Extension methods wiring the MVC infrastructure that serves resources over HTTP.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the CRUD and custom-method controller feature providers, and the MVC conventions
    ///     that route the generated controllers. The CRUD provider doubles as the
    ///     <see cref="IActionDescriptorChangeProvider" /> that repopulates MVC once resources are known.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddSchemataHttpResources(this IServiceCollection services) {
        var provider = new ResourceControllerFeatureProvider();
        var method   = new ResourceMethodControllerFeatureProvider();

        services.TryAddSingleton(provider);
        services.TryAddSingleton(method);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IActionDescriptorChangeProvider, ResourceActionDescriptorChangeProvider>());

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConfigureOptions<MvcOptions>, ResourceMvcOptionsSetup>());

        services.AddMvcCore()
                .ConfigureApplicationPartManager(manager => {
                     if (!manager.FeatureProviders.OfType<ResourceControllerFeatureProvider>().Any()) {
                         manager.FeatureProviders.Add(provider);
                     }

                     if (!manager.FeatureProviders.OfType<ResourceMethodControllerFeatureProvider>().Any()) {
                         manager.FeatureProviders.Add(method);
                     }
                 });

        services.TryAddEnumerable(ServiceDescriptor.KeyedScoped<ILinkContributor, ResourceLinkContributor>(LinkTransports.Http));

        return services;
    }

    private sealed class ResourceActionDescriptorChangeProvider(
        ResourceControllerFeatureProvider provider
    ) : IActionDescriptorChangeProvider
    {
        public IChangeToken GetChangeToken() => provider.GetChangeToken();
    }

    private sealed class ResourceMvcOptionsSetup(
        ResourceRegistry                  registry,
        IOptions<SchemataResourceOptions> options
    ) : IConfigureOptions<MvcOptions>
    {
        public void Configure(MvcOptions mvc) {
            mvc.Conventions.Add(new ResourceControllerConvention(registry, options.Value.AuthenticationScheme));
            mvc.Conventions.Add(new ResourceMethodControllerConvention(registry, options.Value.AuthenticationScheme));
            mvc.ModelMetadataDetailsProviders.Add(new ListRequestBindingMetadataProvider());
        }
    }
}
