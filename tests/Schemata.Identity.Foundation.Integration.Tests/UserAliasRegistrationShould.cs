using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Identity.Foundation;
using Schemata.Identity.Foundation.Services;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Models;
using Schemata.Identity.Skeleton.Services;
using Schemata.Identity.Foundation.Integration.Tests.Fixtures;
using Schemata.Validation.Skeleton.Advisors;
using Xunit;

namespace Schemata.Identity.Foundation.Integration.Tests;

public sealed class UserAliasRegistrationShould
{
    [Theory]
    [InlineData(null)]
    [InlineData(UserNameAliasMode.Disabled)]
    [InlineData(UserNameAliasMode.Enabled)]
    [InlineData(UserNameAliasMode.Explicit)]
    public void UseUserNameAliases_Changes_Which_Login_Input_Is_Accepted(UserNameAliasMode? mode) {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => {
            var identity = schema.UseIdentity();
            if (mode is { } selected) {
                identity.UseUserNameAliases(selected);
            }
        });
        using var app   = builder.Build();
        using var scope = app.Services.CreateScope();

        var resolver = scope.ServiceProvider.GetRequiredService<IUserAliasResolver>();
        if (mode != UserNameAliasMode.Explicit) {
            Assert.Equal("alice", resolver.ResolveLogin(new LoginRequest { Username = "alice", Password = "password" }).Value);
        }
        var automatic = new LoginRequest { EmailAddress = "alice@example.com", Password = "password" };
        var explicitEmail = new LoginRequest {
            UsernameType = "email", EmailAddress = "alice@example.com", Password = "password",
        };

        if (mode == UserNameAliasMode.Enabled) {
            Assert.Equal("alice@example.com", resolver.ResolveLogin(automatic).Value);
        } else {
            Assert.Throws<ValidationException>(() => resolver.ResolveLogin(automatic));
        }

        if (mode == UserNameAliasMode.Explicit) {
            Assert.Equal(UserAliasType.Email, resolver.ResolveLogin(explicitEmail).Type);
        } else {
            Assert.Throws<ValidationException>(() => resolver.ResolveLogin(explicitEmail));
        }
    }

    [Fact]
    public async Task Registration_Validates_Create_Before_Alias_Resolution() {
        var validator = Validator<RegisterRequest>(Operations.Create);
        var resolver = new Mock<IUserAliasResolver>();
        using var host = new IdentityHandlerTestHost(services => {
            services.AddSingleton(validator.Object);
            services.AddSingleton(resolver.Object);
        });

        await Assert.ThrowsAsync<ValidationException>(() => host.Handler.RegisterAsync(new RegisterRequest {
            Username = "alice", Password = "password",
        }, new ClaimsPrincipal()));

        validator.Verify(value => value.AdviseAsync(It.IsAny<AdviceContext>(), Operations.Create,
            It.IsAny<RegisterRequest>(), It.IsAny<IList<ErrorFieldViolation>>(), It.IsAny<CancellationToken>()), Times.Once);
        resolver.Verify(value => value.ResolveRegistration(It.IsAny<RegisterRequest>()), Times.Never);
        host.Users.Verify(value => value.CreateAsync(It.IsAny<SchemataUser>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Rejected_Explicit_Input_Never_Reaches_User_Lookup() {
        using var host = new IdentityHandlerTestHost();
        using var services = new ServiceCollection().BuildServiceProvider();
        var signIn = SignIn(host.Users.Object, services, new ExplicitUserAliasResolver());

        await Assert.ThrowsAsync<ValidationException>(() => signIn.LoginAsync(new LoginRequest {
            EmailAddress = "alice@example.com", Password = "password",
        }, new ClaimsPrincipal(), new AdviceContext(services)));

        host.Users.Verify(value => value.FindByNameAsync(It.IsAny<string>()), Times.Never);
        host.Users.Verify(value => value.FindByEmailAsync(It.IsAny<string>()), Times.Never);
        host.Users.Verify(value => value.FindByPhoneAsync(It.IsAny<string>()), Times.Never);
        host.Users.Verify(value => value.CheckPasswordAsync(It.IsAny<SchemataUser>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Login_Validates_Before_Alias_Resolution() {
        using var host = new IdentityHandlerTestHost();
        var validator = Validator<LoginRequest>(Operations.Authenticate);
        var resolver = new Mock<IUserAliasResolver>();
        using var services = new ServiceCollection().AddSingleton(validator.Object).BuildServiceProvider();
        var signIn = SignIn(host.Users.Object, services, resolver.Object);

        await Assert.ThrowsAsync<ValidationException>(() => signIn.LoginAsync(new LoginRequest {
            Username = "alice", Password = "password",
        }, new ClaimsPrincipal(), new AdviceContext(services)));

        validator.Verify(value => value.AdviseAsync(It.IsAny<AdviceContext>(), Operations.Authenticate,
            It.IsAny<LoginRequest>(), It.IsAny<IList<ErrorFieldViolation>>(), It.IsAny<CancellationToken>()), Times.Once);
        resolver.Verify(value => value.ResolveLogin(It.IsAny<LoginRequest>()), Times.Never);
        host.Users.Verify(value => value.FindByNameAsync(It.IsAny<string>()), Times.Never);
    }

    private static SchemataSignInManager<SchemataUser> SignIn(
        SchemataUserManager<SchemataUser> users, System.IServiceProvider services, IUserAliasResolver resolver
    ) {
        var context = new DefaultHttpContext { RequestServices = services };
        return new(users, new HttpContextAccessor { HttpContext = context },
            Mock.Of<IUserClaimsPrincipalFactory<SchemataUser>>(), Options.Create(new IdentityOptions()),
            NullLogger<SignInManager<SchemataUser>>.Instance, Mock.Of<IAuthenticationSchemeProvider>(),
            Mock.Of<IUserConfirmation<SchemataUser>>(), resolver);
    }

    private static Mock<IValidationAdvisor<TRequest>> Validator<TRequest>(Operations operation) where TRequest : class {
        var validator = new Mock<IValidationAdvisor<TRequest>>();
        validator.SetupGet(value => value.Order).Returns(0);
        validator.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), operation, It.IsAny<TRequest>(),
                   It.IsAny<IList<ErrorFieldViolation>>(), It.IsAny<CancellationToken>()))
               .Callback((AdviceContext _, Operations _, TRequest _, IList<ErrorFieldViolation> errors, CancellationToken _) =>
                   errors.Add(new ErrorFieldViolation { Reason = "REJECTED_REQUEST" }))
               .ReturnsAsync(AdviseResult.Block);
        return validator;
    }
}
