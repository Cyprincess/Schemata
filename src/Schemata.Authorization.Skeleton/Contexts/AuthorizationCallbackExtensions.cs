using Schemata.Authorization.Skeleton.Exceptions;

namespace Schemata.Authorization.Skeleton.Contexts;

/// <summary>Applies validated authorization callback facts to protocol errors.</summary>
public static class AuthorizationCallbackExtensions
{
    /// <summary>Applies the callback captured by the authorization pipeline.</summary>
    public static OAuthException WithCallback<TApp>(this OAuthException exception, AuthorizeContext<TApp> authz)
        where TApp : Entities.SchemataApplication
    {
        return exception.WithCallback(authz.RedirectUri, authz.State, authz.ResponseMode, authz.SessionState);
    }

    /// <summary>Applies a validated callback, or clears callback fields for a local error.</summary>
    public static OAuthException WithCallback(
        this OAuthException exception, string? redirectUri, string? state, string? mode, string? sessionState = null
    ) {
        var hasCallback = !exception.OmitErrorParameters && redirectUri is not null && mode is not null;
        var projected = exception.WithBrowserOutcome(exception.BrowserOperations, hasCallback ? sessionState : null);
        projected.RedirectUri = hasCallback ? redirectUri : null;
        projected.State = hasCallback ? state : null;
        projected.ResponseMode = hasCallback ? mode : null;
        return projected;
    }
}
