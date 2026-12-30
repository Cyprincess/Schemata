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

public class AdviceRequestEmailValidationShould
{
    private static IdentityOperationExecution<IdentityResult<Unit>> Execution(
        IdentityOperation operation,
        ClaimsPrincipal?  principal = null
    ) {
        return new() { Operation = operation, Principal = principal ?? Anonymous };
    }

    [Fact]
    public async Task ThrowsNotFound_WhenUserNotResolved() {
        using var users = Create(new SchemataUser { Email = "alice@example.com" });
        var advisor = new AdviceRequestEmailValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { EmailAddress = "new@example.com" };

        await Assert.ThrowsAsync<NotFoundException>(() => advisor.AdviseAsync(
                                                        ctx, request, Execution(IdentityOperation.ChangeEmail)));
    }

    [Fact]
    public async Task ThrowsValidation_WhenEmailEmpty() {
        using var users = Create(new SchemataUser { Email = "alice@example.com" });
        var advisor = new AdviceRequestEmailValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { EmailAddress = "" };

        await Assert.ThrowsAsync<ValidationException>(() => advisor.AdviseAsync(
                                                          ctx, request, Execution(IdentityOperation.ChangeEmail, Alice)));
    }

    [Fact]
    public async Task ThrowsNoContent_WhenSameEmail() {
        using var users = Create(new SchemataUser { Email = "alice@example.com" });
        var advisor = new AdviceRequestEmailValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { EmailAddress = "ALICE@EXAMPLE.COM" };

        await Assert.ThrowsAsync<NoContentException>(() => advisor.AdviseAsync(
                                                         ctx, request, Execution(IdentityOperation.ChangeEmail, Alice)));
    }

    [Fact]
    public async Task Continues_WhenNewEmailDifferent() {
        using var users = Create(new SchemataUser { Email = "alice@example.com" });
        var advisor = new AdviceRequestEmailValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest { EmailAddress = "new@example.com" };

        var result = await advisor.AdviseAsync(ctx, request, Execution(IdentityOperation.ChangeEmail, Alice));

        Assert.Equal(AdviseResult.Continue, result);
    }

    [Fact]
    public async Task Skips_ForOtherOperations() {
        using var users = Create(new SchemataUser { Email = "alice@example.com" });
        var advisor = new AdviceRequestEmailValidation<SchemataUser>(users);
        var ctx     = new AdviceContext(null!);
        var request = new ProfileRequest();

        var result = await advisor.AdviseAsync(ctx, request, Execution(IdentityOperation.Login));

        Assert.Equal(AdviseResult.Continue, result);
    }

}
