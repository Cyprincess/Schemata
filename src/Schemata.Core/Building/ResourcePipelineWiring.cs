using System;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Core.Building;

public sealed record ResourcePipelineWiring(
    Func<ResourceRegistration, IReadOnlyList<ResourceMethodRegistration>> PrepareMethods,
    Action<IServiceCollection, ResourceRegistration, ResourcePipelineStageOptions> RegisterResource,
    Action<IServiceCollection, ResourceRegistration, ResourceMethodRegistration, ResourcePipelineStageOptions> RegisterMethod,
    Action<IServiceCollection, ResourceRegistration, IReadOnlyList<ResourceMethodRegistration>> RegisterAuthentication,
    Action<IServiceCollection, ResourceRegistration, IReadOnlyList<ResourceMethodRegistration>> RegisterAuthorization
);
