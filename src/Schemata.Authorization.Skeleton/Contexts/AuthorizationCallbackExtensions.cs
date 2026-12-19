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
        if (exception.OmitErrorParameters || redirectUri is null || mode is null) {
            exception.RedirectUri = null;
            exception.State = null;
            exception.ResponseMode = null;
            exception.SessionState = null;
            return exception;
        }

        exception.RedirectUri = redirectUri;
        exception.State = state;
        exception.ResponseMode = mode;
        exception.SessionState = sessionState;
        return exception;
    }
}
