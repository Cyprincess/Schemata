using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;

namespace Schemata.Authorization.Skeleton.Services;

/// <summary>Authenticates the presented access token before the handler validates request proof and policy.</summary>
public interface IAccessTokenValidator<TApp, TSecurity, TToken>
    where TApp : SchemataApplication
    where TSecurity : SchemataSecurity
    where TToken : SchemataToken
{
    /// <summary>Returns the authenticated token and nonce scope, or null for invalid credentials.</summary>
    /// <param name="token">The presented access token.</param>
    /// <param name="scheme">The registered authentication scheme used as the principal's authentication type.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ValidatedAccessToken?> ValidateAsync(string token, string scheme, CancellationToken ct = default);
}

/// <summary>The verified internal principal and the application's resource-server nonce scope.</summary>
public sealed record ValidatedAccessToken(ClaimsPrincipal Principal, string Resource, string NonceScope, string? ProofThumbprint);
