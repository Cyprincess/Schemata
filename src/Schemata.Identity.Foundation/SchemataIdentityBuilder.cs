using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;
using Schemata.Core.Features;
using Schemata.Identity.Skeleton.Entities;

namespace Schemata.Identity.Foundation;

public sealed class SchemataIdentityBuilder<TUser, TRole>
    where TUser : SchemataUser, new()
    where TRole : SchemataRole
{
    internal SchemataIdentityBuilder(SchemataOptions schemata, IServiceCollection services) {
        Schemata = schemata;
        Services = services;
    }

    public SchemataOptions Schemata { get; }

    public IServiceCollection Services { get; }

    public void AddFeature<T>()
        where T : ISimpleFeature {
        Schemata.AddFeature<T>();
    }
}
