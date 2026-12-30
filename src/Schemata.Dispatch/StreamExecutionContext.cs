using System.Security.Claims;
using Schemata.Abstractions.Advisors;

namespace Schemata.Dispatch;

public sealed class StreamExecutionContext(AdviceContext advice, ClaimsPrincipal? principal)
{
    public AdviceContext Advice { get; } = advice;
    public ClaimsPrincipal? Principal { get; } = principal;
}
