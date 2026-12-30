using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Errors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Identity.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Services;
using Schemata.Identity.Skeleton.Stores;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Identity.Tests;

public class IdentityResourceOwnerPasswordValidatorShould
{
    private const string Password = "correct-password";

    [Fact]
    public async Task Admitted_User_Uses_Canonical_Principal_Factory_Without_Cookie_Sign_In() {
        var host = CreateValidator(SignInResult.Success);

        var principal = await host.validator.ValidateAsync(new(), "alice", Password, CancellationToken.None);

        Assert.NotNull(principal);
        Assert.Equal("users/alice", Assert.Single(principal.Claims, claim => claim.Type == IdentityClaims.Subject).Value);
        host.sign.Verify(value => value.CheckPasswordSignInAsync(host.user, Password, true), Times.Once);
        host.sign.Verify(value => value.IsTwoFactorEnabledAsync(host.user), Times.Once);
        host.claims.Verify(value => value.CreateAsync(host.user), Times.Once);
        host.sign.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Unknown_User_Is_Rejected() {
        var host = CreateValidator(SignInResult.Failed, unknownUser: true);

        var principal = await host.validator.ValidateAsync(new(), "alice", Password, CancellationToken.None);

        Assert.Null(principal);
        host.sign.VerifyNoOtherCalls();
        host.claims.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Locked_Out_User_Is_Rejected() {
        await AssertRejected(SignInResult.LockedOut);
    }

    [Fact]
    public async Task Two_Factor_User_With_Correct_Password_Is_Rejected() {
        var host = CreateValidator(SignInResult.Success, twoFactor: true);

        var principal = await host.validator.ValidateAsync(new(), "alice", Password, CancellationToken.None);

        Assert.Null(principal);
        host.sign.Verify(value => value.CheckPasswordSignInAsync(host.user, Password, true), Times.Once);
        host.sign.Verify(value => value.IsTwoFactorEnabledAsync(host.user), Times.Once);
        host.claims.VerifyNoOtherCalls();
        host.sign.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Not_Allowed_User_Is_Rejected() {
        await AssertRejected(SignInResult.NotAllowed);
    }

    private static async Task AssertRejected(SignInResult result) {
        var host = CreateValidator(result);

        var principal = await host.validator.ValidateAsync(new(), "alice", Password, CancellationToken.None);

        Assert.Null(principal);
        host.sign.Verify(value => value.CheckPasswordSignInAsync(host.user, Password, true), Times.Once);
        host.claims.VerifyNoOtherCalls();
        host.sign.VerifyNoOtherCalls();
    }

    private static (
        IdentityResourceOwnerPasswordValidator<SchemataUser> validator,
        SchemataUser user,
        Mock<SignInManager<SchemataUser>> sign,
        Mock<IUserClaimsPrincipalFactory<SchemataUser>> claims
    ) CreateValidator(SignInResult result, SchemataUser? user = null, bool unknownUser = false, bool twoFactor = false)
    {
        user ??= new() { UserName = "alice", CanonicalName = "users/alice" };
        var users = new Mock<SchemataUserManager<SchemataUser>>(MockBehavior.Loose,
            Mock.Of<IServiceProvider>(), Mock.Of<IUserStore<SchemataUser>>(), Options.Create(new IdentityOptions()),
            new PasswordHasher<SchemataUser>(), Array.Empty<IUserValidator<SchemataUser>>(),
            Array.Empty<IPasswordValidator<SchemataUser>>(), new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(), NullLogger<SchemataUserManager<SchemataUser>>.Instance);
        users.Setup(value => value.FindByNameAsync("alice")).ReturnsAsync(unknownUser ? null : user);
        var claims = new Mock<IUserClaimsPrincipalFactory<SchemataUser>>(MockBehavior.Strict);
        claims.Setup(value => value.CreateAsync(user)).ReturnsAsync(new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(IdentityClaims.Subject, "users/alice"),
        ], "Identity.Application")));
        var sign = new Mock<SignInManager<SchemataUser>>(MockBehavior.Loose,
            users.Object, Mock.Of<IHttpContextAccessor>(), claims.Object,
            Options.Create(new IdentityOptions()), NullLogger<SignInManager<SchemataUser>>.Instance,
            Mock.Of<IAuthenticationSchemeProvider>(), Mock.Of<IUserConfirmation<SchemataUser>>());
        sign.Setup(value => value.CheckPasswordSignInAsync(user, Password, true)).ReturnsAsync(result);
        sign.Setup(value => value.IsTwoFactorEnabledAsync(user)).ReturnsAsync(twoFactor);
        var validator = new IdentityResourceOwnerPasswordValidator<SchemataUser>(users.Object, sign.Object, claims.Object);
        sign.Invocations.Clear();
        return (validator, user, sign, claims);
    }
}
