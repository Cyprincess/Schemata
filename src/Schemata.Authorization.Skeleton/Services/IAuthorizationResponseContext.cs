namespace Schemata.Authorization.Skeleton.Services;

/// <summary>
///     Scoped carrier for per-response OpenID Connect parameters produced during authorization
///     validation or sign-in issuance.
/// </summary>
public interface IAuthorizationResponseContext
{
    /// <summary>OpenID Connect session management <c>session_state</c> value for callback rendering.</summary>
    string? SessionState { get; set; }
}
