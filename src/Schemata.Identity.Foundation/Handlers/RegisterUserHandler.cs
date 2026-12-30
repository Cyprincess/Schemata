using System.Threading;
using System.Threading.Tasks;
using Schemata.Identity.Foundation.Commands;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Dispatch;
using Schemata.Abstractions.Advisors;

namespace Schemata.Identity.Foundation.Handlers;

internal sealed class RegisterUserHandler<TUser>(IdentityOperationHandler<TUser> operations)
    : IRequestHandler<RegisterUserRequest<TUser>, SignInDecision>
    where TUser : SchemataUser, new()
{
    public Task<SignInDecision> HandleAsync(
        RegisterUserRequest<TUser> request,
        AdviceContext              context,
        CancellationToken          ct = default
    ) {
        if (request.Principal is null) {
            return Task.FromResult(new SignInDecision(IdentityStatus.Challenge, null, null, false, false));
        }

        return operations.RegisterAsync(IdentityRequestHandler.Require(request).Request, request.Principal, context, ct);
    }
}