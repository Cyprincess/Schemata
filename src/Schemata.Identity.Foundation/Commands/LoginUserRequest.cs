using System.Security.Claims;
using System.Text.Json.Serialization;
using Schemata.Dispatch;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Models;

namespace Schemata.Identity.Foundation.Commands;

/// <summary>Requests authentication of an identity user.</summary>
public sealed record LoginUserRequest<TUser>(
    LoginRequest     Request,
    ClaimsPrincipal? Principal,
    string?          RememberedTwoFactorUserId = null
) : ICommand<SignInDecision>, IRequestPrincipal
    where TUser : SchemataUser, new()
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; } = Principal;
}
