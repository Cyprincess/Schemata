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

public class AdviceRequestPhoneValidationShould
{
    private static IdentityOperationExecution<IdentityResult<Unit>> Execution(
        IdentityOperation operation,
        ClaimsPrincipal?  principal = null
    ) {
        return new() { Operation = operation, Principal = principal ?? Anonymous };
    }

    [Fact]
    public async Task ThrowsNotFound_WhenUserNotResolved() {
        using var users = Create(new SchemataUser { PhoneNumber = "+15551234567" });
        var advisor = new AdviceRequestPhoneValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { PhoneNumber = "+15559999999" };

        await Assert.ThrowsAsync<NotFoundException>(() => advisor.AdviseAsync(
                                                        ctx, request, Execution(IdentityOperation.ChangePhone)));
    }

    [Fact]
    public async Task ThrowsValidation_WhenPhoneEmpty() {
        using var users = Create(new SchemataUser { PhoneNumber = "+15551234567" });
        var advisor = new AdviceRequestPhoneValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { PhoneNumber = "" };

        await Assert.ThrowsAsync<ValidationException>(() => advisor.AdviseAsync(
                                                          ctx, request, Execution(IdentityOperation.ChangePhone, Alice)));
    }

    [Fact]
    public async Task ThrowsNoContent_WhenSamePhone() {
        using var users = Create(new SchemataUser { PhoneNumber = "+15551234567" });
        var advisor = new AdviceRequestPhoneValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { PhoneNumber = "+15551234567" };

        await Assert.ThrowsAsync<NoContentException>(() => advisor.AdviseAsync(
                                                         ctx, request, Execution(IdentityOperation.ChangePhone, Alice)));
    }

    [Fact]
    public async Task Continues_WhenNewPhoneDifferent() {
        using var users = Create(new SchemataUser { PhoneNumber = "+15551234567" });
        var advisor = new AdviceRequestPhoneValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { PhoneNumber = "+15559999999" };

        var result = await advisor.AdviseAsync(ctx, request, Execution(IdentityOperation.ChangePhone, Alice));

        Assert.Equal(AdviseResult.Continue, result);
    }

    [Fact]
    public async Task Skips_ForOtherOperations() {
        using var users = Create(new SchemataUser { PhoneNumber = "+15551234567" });
        var advisor = new AdviceRequestPhoneValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest();

        var result = await advisor.AdviseAsync(ctx, request, Execution(IdentityOperation.Login));

        Assert.Equal(AdviseResult.Continue, result);
    }

}
