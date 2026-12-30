using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Identity.Foundation;
using Schemata.Identity.Foundation.Services;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Xunit;

namespace Schemata.Identity.Foundation.Tests;

public class AdministrativeAdmissionShould
{
    [Fact]
    public async Task Inactive_User_Fails_Password_Before_Credential_Creation() {
        var store = new Mock<IUserStore<SchemataUser>>();
        var options = Options.Create(new IdentityOptions());
        var users = new Mock<SchemataUserManager<SchemataUser>>(MockBehavior.Loose,
            Mock.Of<IServiceProvider>(), store.Object, options, new PasswordHasher<SchemataUser>(),
            Array.Empty<IUserValidator<SchemataUser>>(), Array.Empty<IPasswordValidator<SchemataUser>>(),
            new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(),
            NullLogger<SchemataUserManager<SchemataUser>>.Instance);
        using var manager = users.Object;
        var user = new SchemataUser { UserName = "inactive", AdministrativelyActive = false };
        users.Setup(value => value.IsAdministrativelyActiveAsync(user, It.IsAny<CancellationToken>()))
             .ReturnsAsync(false);
        users.SetupGet(value => value.SupportsUserLockout).Returns(true);
        var claims = new Mock<IUserClaimsPrincipalFactory<SchemataUser>>(MockBehavior.Strict);
        var authentication = new Mock<IAuthenticationService>(MockBehavior.Strict);
        using var services = new ServiceCollection().AddSingleton(authentication.Object).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var sign = new SchemataSignInManager<SchemataUser>(manager,
            new HttpContextAccessor { HttpContext = context }, claims.Object, options,
            NullLogger<SignInManager<SchemataUser>>.Instance, Mock.Of<IAuthenticationSchemeProvider>(),
            Mock.Of<IUserConfirmation<SchemataUser>>(),
            new DisabledUserAliasResolver());

        var result = await sign.CheckPasswordSignInAsync(user, "correct-password", false);

        Assert.True(result.IsNotAllowed);
        users.Verify(manager => manager.CheckPasswordAsync(It.IsAny<SchemataUser>(), It.IsAny<string>()), Times.Never);
        claims.Verify(factory => factory.CreateAsync(It.IsAny<SchemataUser>()), Times.Never);
        authentication.VerifyNoOtherCalls();
    }

}
