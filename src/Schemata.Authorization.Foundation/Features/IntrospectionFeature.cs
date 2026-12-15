using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Extensions;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Foundation.Queries;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Messaging.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Core;

using Schemata.Authorization.Foundation.Controllers;

namespace Schemata.Authorization.Foundation.Features;

/// <summary>
///     Registers the Token Introspection endpoint per
///     <seealso href="https://www.rfc-editor.org/rfc/rfc7662.html">RFC 7662: OAuth 2.0 Token Introspection</seealso>:
///     handler, resource protection and token validation advisors, and discovery metadata.
/// </summary>
/// <typeparam name="TApp">The application entity type.</typeparam>
/// <typeparam name="TSecurity">The security entity type.</typeparam>
/// <typeparam name="TToken">The token entity type.</typeparam>
/// <remarks>
///     Installed via <c>UseIntrospection()</c> on <c>SchemataAuthorizationBuilder</c>
///     .
/// </remarks>
public sealed class IntrospectionFeature<TApp, TSecurity, TToken> : IAuthorizationFlowFeature
    where TApp : SchemataApplication
    where TSecurity : SchemataSecurity, new()
    where TToken : SchemataToken, new()
{
    #region IAuthorizationFlowFeature Members

    public int Order => IntrospectionFeature.DefaultOrder;

    public void ConfigureServices(IServiceCollection services, SchemataOptions schemata, Configurators configurators) {

        services.EnableCapability(schemata, AuthorizationCapabilities.Introspect);
        services.TryAddScoped<IntrospectionEndpoint, IntrospectionHandler<TApp, TSecurity, TToken>>();
        services.TryAddScoped<
            IRequestHandler<IntrospectionEndpointQuery, IntrospectionResponse>,
            EndpointDispatchHandler<IntrospectionEndpointQuery, IntrospectionEndpoint, IntrospectionResponse>>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IDiscoveryAdvisor, AdviceDiscoveryIntrospection>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIntrospectionAdvisor<TApp>, AdviceIntrospectionProtectedResource<TApp>>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IIntrospectionAdvisor<TApp>, AdviceIntrospectionTokenValidation<TApp>>());
    }

    #endregion
}


/// <summary>
///     Ordering anchor for <see cref="IntrospectionFeature" /> so successor features can chain
///     off its <c>DefaultOrder</c> without naming type arguments.
/// </summary>
internal static class IntrospectionFeature
{
    /// <summary>The default feature ordering value (chained after its predecessor).</summary>
    public const int DefaultOrder = UserInfoFeature.DefaultOrder + 100;
}
