using System.Security.Claims;
using System.Text.Json.Serialization;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Models;
using Schemata.Dispatch;

namespace Schemata.Identity.Foundation.Commands;

/// <summary>Requests registration of an identity user.</summary>
public sealed record RegisterUserRequest<TUser>(RegisterRequest Request, ClaimsPrincipal? Principal)
    : ICommand<SignInDecision>, IRequestPrincipal
    where TUser : SchemataUser, new()
{
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; } = Principal;
}
