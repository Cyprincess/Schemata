using System;
using Humanizer;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Security.Skeleton;

namespace Schemata.Security.Foundation;

/// <summary>
///     Prefers a keyed permission for the entity type and operation, falling back to
///     <c>{entity}.{operation}</c> in kebab-case.
/// </summary>
public sealed class DefaultPermissionResolver(IServiceProvider services) : IPermissionResolver
{
    #region IPermissionResolver Members

    public string Resolve(string operation, Type entity) =>
        services.GetKeyedService<string>((entity, operation)) ?? $"{entity.Name.Kebaberize()}.{operation.Kebaberize()}";

    #endregion
}
