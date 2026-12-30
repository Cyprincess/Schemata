using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Errors;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Identity.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Identity.Foundation;
using Schemata.Identity.Foundation.Services;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Services;
using Schemata.Identity.Skeleton.Stores;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Identity.Tests;

public class IdentityResourceOwnerPasswordAdmissionShould
{
    private const string Password = "correct-password";

    [Fact]
    public async Task Administratively_Inactive_User_Is_Rejected_By_Pre_Sign_In_Check() {
        var store = new Mock<IUserStore<SchemataUser>>();
        var options = Options.Create(new IdentityOptions());
        var users = new Mock<SchemataUserManager<SchemataUser>>(MockBehavior.Loose,
            Mock.Of<IServiceProvider>(), store.Object, options, new PasswordHasher<SchemataUser>(),
            Array.Empty<IUserValidator<SchemataUser>>(), Array.Empty<IPasswordValidator<SchemataUser>>(),
            new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(),
            NullLogger<SchemataUserManager<SchemataUser>>.Instance);
        var user = new SchemataUser { UserName = "alice", AdministrativelyActive = false };
        users.Setup(value => value.FindByNameAsync("alice")).ReturnsAsync(user);
        users.Setup(value => value.IsAdministrativelyActiveAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        users.SetupGet(value => value.SupportsUserLockout).Returns(true);
        var claims = new Mock<IUserClaimsPrincipalFactory<SchemataUser>>(MockBehavior.Strict);
        var authentication = new Mock<IAuthenticationService>(MockBehavior.Strict);
        using var services = new ServiceCollection().AddSingleton(authentication.Object).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        using var manager = users.Object;
        var sign = new SchemataSignInManager<SchemataUser>(manager,
            new HttpContextAccessor { HttpContext = context }, claims.Object, options,
            NullLogger<SignInManager<SchemataUser>>.Instance, Mock.Of<IAuthenticationSchemeProvider>(),
            Mock.Of<IUserConfirmation<SchemataUser>>(),
            new DisabledUserAliasResolver());
        var validator = new IdentityResourceOwnerPasswordValidator<SchemataUser>(manager, sign, claims.Object);

        var principal = await validator.ValidateAsync(new(), "alice", Password, CancellationToken.None);

        Assert.Null(principal);
        users.Verify(value => value.CheckPasswordAsync(It.IsAny<SchemataUser>(), It.IsAny<string>()), Times.Never);
        claims.VerifyNoOtherCalls();
        authentication.VerifyNoOtherCalls();
    }
}
