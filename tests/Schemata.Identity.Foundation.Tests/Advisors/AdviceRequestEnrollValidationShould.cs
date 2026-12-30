using System.Security.Claims;
using System.Threading.Tasks;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Identity.Foundation.Advisors;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Models;
using Xunit;
using static Schemata.Identity.Foundation.Tests.Advisors.AdvisorUserManager;

namespace Schemata.Identity.Foundation.Tests.Advisors;

public class AdviceRequestEnrollValidationShould
{
    private static IdentityOperationExecution<IdentityResult<Unit>> Execution(
        IdentityOperation operation,
        ClaimsPrincipal?  principal = null
    ) {
        return new() { Operation = operation, Principal = principal ?? Anonymous };
    }

    [Fact]
    public async Task ThrowsNotFound_WhenUserNotResolved() {
        using var manager = Create(new SchemataUser());
        var advisor = new AdviceRequestEnrollValidation<SchemataUser>(manager);
        var ctx     = new AdviceContext(null!);
        var request = new AuthenticatorRequest { TwoFactorCode = "123456" };

        await Assert.ThrowsAsync<NotFoundException>(() => advisor.AdviseAsync(
                                                        ctx, request, Execution(IdentityOperation.Enroll)));
    }

    [Fact]
    public async Task ThrowsValidation_WhenTwoFactorCodeEmpty() {
        using var manager = Create(new SchemataUser());
        var advisor = new AdviceRequestEnrollValidation<SchemataUser>(manager);
        var ctx     = new AdviceContext(null!);
        var request = new AuthenticatorRequest();

        await Assert.ThrowsAsync<ValidationException>(() => advisor.AdviseAsync(
                                                          ctx, request, Execution(IdentityOperation.Enroll, Alice)));
    }

    [Fact]
    public async Task Skips_ForNonEnrollOperations() {
        using var manager = Create(new SchemataUser());
        var advisor = new AdviceRequestEnrollValidation<SchemataUser>(manager);
        var ctx     = new AdviceContext(null!);
        var request = new AuthenticatorRequest();

        var result = await advisor.AdviseAsync(ctx, request, Execution(IdentityOperation.Downgrade));

        Assert.Equal(AdviseResult.Continue, result);
    }

}
