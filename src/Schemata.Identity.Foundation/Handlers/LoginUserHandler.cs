using System.Threading;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Identity.Foundation.Commands;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Entities;

namespace Schemata.Identity.Foundation.Handlers;

internal sealed class LoginUserHandler<TUser>(SchemataSignInManager<TUser> sign)
    : IRequestHandler<LoginUserRequest<TUser>, SignInDecision>
    where TUser : SchemataUser, new()
{
    public Task<SignInDecision> HandleAsync(
        LoginUserRequest<TUser> request,
        AdviceContext           context,
        CancellationToken       ct = default
    ) {
        if (request.Principal is null) {
            return Task.FromResult(new SignInDecision(IdentityStatus.Challenge, null, null, false, false));
        }

        var validated = IdentityRequestHandler.Require(request);
        return sign.LoginAsync(validated.Request, request.Principal, context, ct, validated.RememberedTwoFactorUserId);
    }
}
