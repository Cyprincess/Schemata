using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Advisors;

internal sealed class AdviceAuthorizationRequestRepresentation<TApp> : IAuthorizeRequestAdvisor<TApp>
    where TApp : SchemataApplication
{
    public int Order => SchemataConstants.Orders.Max;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext          ctx,
        AuthorizeContext<TApp> authz,
        CancellationToken      ct = default
    ) {
        return AdvicePushedAuthorizationRequestRepresentation<TApp>.Validate(authz);
    }
}

internal sealed class AdvicePushedAuthorizationRequestRepresentation<TApp> : IPushedAuthorizeAdvisor<TApp>
    where TApp : SchemataApplication
{
    public int Order => AdviceAuthorizeClientAndRedirect.DefaultOrder - 500;

    public Task<AdviseResult> AdviseAsync(
        AdviceContext          ctx,
        AuthorizeContext<TApp> authz,
        CancellationToken      ct = default
    ) {
        return Validate(authz);
    }

    internal static Task<AdviseResult> Validate(AuthorizeContext<TApp> authz) {
        if (!string.IsNullOrWhiteSpace(authz.Request?.RequestUri) && authz.ResolvedRequestUri != authz.Request.RequestUri) {
            throw new OAuthException(OAuthErrors.RequestUriNotSupported, AuthorizationResources.REQUEST_URI_NOT_SUPPORTED);
        }

        if (!string.IsNullOrWhiteSpace(authz.Request?.Request) && authz.ResolvedRequestObject != authz.Request.Request) {
            throw new OAuthException(OAuthErrors.RequestNotSupported, AuthorizationResources.REQUEST_NOT_SUPPORTED);
        }

        return Task.FromResult(AdviseResult.Continue);
    }
}
