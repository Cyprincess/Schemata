using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Core.Features;

/// <summary>
///     Optional phase run by <see cref="SchemataBuilder" /> after every feature's
///     <see cref="ISimpleFeature.ConfigureServices" /> has completed.
/// </summary>
public interface IFeatureFinalizer
{
    void FinalizeServices(
        IServiceCollection  services,
        SchemataOptions     schemata,
        Configurators       configurators,
        IConfiguration      configuration,
        IWebHostEnvironment environment
    );
}
