using Microsoft.Extensions.DependencyInjection;
using Schemata.Core;

namespace Schemata.Authorization.Foundation;

public interface IAuthorizationBuilder
{
    SchemataOptions Schemata { get; }

    IServiceCollection Services { get; }
}
