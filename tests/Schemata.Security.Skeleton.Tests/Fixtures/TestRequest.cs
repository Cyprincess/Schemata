using System.Security.Claims;
using Schemata.Dispatch;

namespace Schemata.Security.Skeleton.Tests.Fixtures;

public sealed class TestRequest(ClaimsPrincipal? principal) : IRequest<string>, IRequestPrincipal
{
    public ClaimsPrincipal? Principal { get; set; } = principal;
}