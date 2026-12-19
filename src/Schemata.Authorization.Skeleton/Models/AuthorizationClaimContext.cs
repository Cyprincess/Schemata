using Schemata.Authorization.Skeleton.Services;

namespace Schemata.Authorization.Skeleton.Models;

public sealed class AuthorizationClaimContext
{
    public AuthorizationGrantContext? Grant { get; init; }
    /// <summary>The subject already bound to the verified UserInfo access token, when present.</summary>
    public string? IssuedSubject { get; init; }
    public System.Collections.Generic.IReadOnlyCollection<string>? AccessResources { get; init; }
    public ClaimsRequest? RequestedClaims { get; init; }
    public DpopBinding? Dpop { get; init; }
    public TokenResponse? TokenResponse { get; set; }
    public AuthorizationResult? Result { get; set; }
}
