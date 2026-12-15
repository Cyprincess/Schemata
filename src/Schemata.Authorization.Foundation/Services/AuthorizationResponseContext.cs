using Schemata.Authorization.Skeleton.Services;

namespace Schemata.Authorization.Foundation.Services;

internal sealed class AuthorizationResponseContext : IAuthorizationResponseContext
{
    public string? SessionState { get; set; }
}
