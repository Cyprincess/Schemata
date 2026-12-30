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

public class AdviceRequestPasswordValidationShould
{
    private static IdentityOperationExecution<IdentityResult<Unit>> Execution(
        IdentityOperation operation,
        ClaimsPrincipal?  principal = null
    ) {
        return new() { Operation = operation, Principal = principal ?? Anonymous };
    }

    [Fact]
    public async Task ThrowsNotFound_WhenUserNotResolved() {
        using var users = Create(new SchemataUser());
        var advisor = new AdviceRequestPasswordValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { OldPassword = "old", NewPassword = "new" };

        await Assert.ThrowsAsync<NotFoundException>(() => advisor.AdviseAsync(
                                                        ctx, request, Execution(IdentityOperation.ChangePassword)));
    }

    [Fact]
    public async Task ThrowsValidation_WhenOldPasswordEmpty() {
        using var users = Create(new SchemataUser());
        var advisor = new AdviceRequestPasswordValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { NewPassword = "new" };

        await Assert.ThrowsAsync<ValidationException>(() => advisor.AdviseAsync(
                                                          ctx, request, Execution(IdentityOperation.ChangePassword, Alice)));
    }

    [Fact]
    public async Task ThrowsValidation_WhenNewPasswordEmpty() {
        using var users = Create(new SchemataUser());
        var advisor = new AdviceRequestPasswordValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { OldPassword = "old" };

        await Assert.ThrowsAsync<ValidationException>(() => advisor.AdviseAsync(
                                                          ctx, request, Execution(IdentityOperation.ChangePassword, Alice)));
    }

    [Fact]
    public async Task ThrowsNoContent_WhenSamePassword() {
        using var users = Create(new SchemataUser());
        var advisor = new AdviceRequestPasswordValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { OldPassword = "same", NewPassword = "same" };

        await Assert.ThrowsAsync<NoContentException>(() => advisor.AdviseAsync(
                                                         ctx, request, Execution(IdentityOperation.ChangePassword, Alice)));
    }

    [Fact]
    public async Task Continues_WhenPasswordsDifferOnlyByCase() {
        using var users = Create(new SchemataUser());
        var advisor = new AdviceRequestPasswordValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { OldPassword = "Password", NewPassword = "password" };

        var result = await advisor.AdviseAsync(ctx, request, Execution(IdentityOperation.ChangePassword, Alice));

        Assert.Equal(AdviseResult.Continue, result);
    }

    [Fact]
    public async Task Skips_ForOtherOperations() {
        using var users = Create(new SchemataUser());
        var advisor = new AdviceRequestPasswordValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest();

        var result = await advisor.AdviseAsync(ctx, request, Execution(IdentityOperation.Login));

        Assert.Equal(AdviseResult.Continue, result);
    }

}
