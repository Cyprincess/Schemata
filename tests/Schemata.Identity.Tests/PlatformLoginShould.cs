using System;
using System.Collections.Generic;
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
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using static Schemata.Abstractions.SchemataConstants;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Identity.Foundation;
using Schemata.Identity.Foundation.Services;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Advisors;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Models;
using Schemata.Identity.Skeleton.Services;
using Schemata.Identity.Skeleton.Stores;
using Xunit;
using PlatformResult = Microsoft.AspNetCore.Identity.IdentityResult;

namespace Schemata.Identity.Tests;

[Trait("Layer", "Integration")]
public class PlatformLoginShould
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_Lockout_Persistence_Prevents_Final_Issuance(bool reset) {
        var store = new Mock<IUserStore<SchemataUser>>();
        var options = Options.Create(new IdentityOptions());
        using var users = new Mock<SchemataUserManager<SchemataUser>>(MockBehavior.Loose, Mock.Of<IServiceProvider>(),
            store.Object, options, new PasswordHasher<SchemataUser>(),
            Array.Empty<IUserValidator<SchemataUser>>(), Array.Empty<IPasswordValidator<SchemataUser>>(),
            new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(),
            NullLogger<SchemataUserManager<SchemataUser>>.Instance).Object;
        var mockedUsers = Mock.Get(users);
        var user = new SchemataUser { UserName = "alice" };
        mockedUsers.Setup(u => u.FindByNameAsync("alice")).ReturnsAsync(user);
        mockedUsers.Setup(u => u.IsAdministrativelyActiveAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        mockedUsers.Setup(u => u.CheckPasswordAsync(user, "password")).ReturnsAsync(true);
        mockedUsers.SetupGet(u => u.SupportsUserLockout).Returns(true);
        mockedUsers.SetupGet(u => u.SupportsUserTwoFactor).Returns(true);
        mockedUsers.Setup(u => u.GetTwoFactorEnabledAsync(user)).ReturnsAsync(true);
        mockedUsers.Setup(u => u.GetValidTwoFactorProvidersAsync(user)).ReturnsAsync(new List<string> { options.Value.Tokens.AuthenticatorTokenProvider });
        mockedUsers.Setup(u => u.GetUserIdAsync(user)).ReturnsAsync("user-id");
        mockedUsers.Setup(u => u.VerifyTwoFactorTokenAsync(user, options.Value.Tokens.AuthenticatorTokenProvider, "123456")).ReturnsAsync(reset);
        var conflict = PlatformResult.Failed(new IdentityErrorDescriber().ConcurrencyFailure());
        mockedUsers.Setup(u => u.ResetAccessFailedCountAsync(user)).ReturnsAsync(conflict);
        mockedUsers.Setup(u => u.AccessFailedAsync(user)).ReturnsAsync(conflict);
        var authentication = new Mock<IAuthenticationService>();
        authentication.Setup(a => a.AuthenticateAsync(It.IsAny<HttpContext>(), It.IsAny<string>())).ReturnsAsync(AuthenticateResult.NoResult());
        var observer = new Mock<IHostSignInObserver>();
        var advisor = new Mock<IIdentityLoginAdvisor>();
        using var services = new ServiceCollection().AddSingleton(authentication.Object).AddSingleton(advisor.Object).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var schemes = new Mock<IAuthenticationSchemeProvider>();
        var advice = new AdviceContext(services);
        var sign = new SchemataSignInManager<SchemataUser>(users, new HttpContextAccessor { HttpContext = context },
            Mock.Of<IUserClaimsPrincipalFactory<SchemataUser>>(), options, NullLogger<SignInManager<SchemataUser>>.Instance,
            schemes.Object, Mock.Of<IUserConfirmation<SchemataUser>>(),
            new DisabledUserAliasResolver(), [observer.Object]);

        await Assert.ThrowsAsync<UnauthenticatedException>(() => sign.LoginAsync(new LoginRequest {
            Username = "alice", Password = "password", TwoFactorCode = "123456", UseCookies = true,
        }, new ClaimsPrincipal(), advice));

        authentication.Verify(a => a.SignInAsync(It.IsAny<HttpContext>(), It.Is<string>(s =>
            s == IdentityConstants.ApplicationScheme || s == IdentityConstants.BearerScheme),
            It.IsAny<ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()), Times.Never);
        observer.Verify(o => o.OnSigningInAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>()), Times.Never);
        advisor.Verify(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<SchemataUser>(), It.IsAny<LoginRequest>(), It.IsAny<IHandledResponse<IdentityResult<ClaimsPrincipal>>>(), It.IsAny<CancellationToken>()), Times.Never);
        if (reset) mockedUsers.Verify(u => u.ResetAccessFailedCountAsync(user), Times.Once);
        else mockedUsers.Verify(u => u.AccessFailedAsync(user), Times.Once);
    }

    [Theory]
    [InlineData("trailing ")]
    [InlineData("two  spaces")]
    [InlineData("a·b")]
    public async Task Malformed_Username_Fails_Login_Without_Lookup_Or_Credential_Work(string userName) {
        var repository = new Mock<IRepository<SchemataUser>>(MockBehavior.Strict);
        var authentication = new Mock<IAuthenticationService>();
        var observer = new Mock<IHostSignInObserver>();
        var advisor = new Mock<IIdentityLoginAdvisor>();
        var registrations = new ServiceCollection();
        registrations.AddSingleton(repository.Object);
        registrations.AddSingleton<ILookupNormalizer, UsernameCaseMappedNormalizer>();
        registrations.AddSingleton(Mock.Of<IRepository<SchemataUserClaim>>());
        registrations.AddSingleton(Mock.Of<IRepository<SchemataUserRole>>());
        registrations.AddSingleton(Mock.Of<IRepository<SchemataUserLogin>>());
        registrations.AddSingleton(Mock.Of<IRepository<SchemataUserToken>>());
        registrations.AddSingleton(authentication.Object);
        registrations.AddSingleton(advisor.Object);
        using var services = registrations.BuildServiceProvider();
        var store = new SchemataUserStore<SchemataUser, SchemataRole, SchemataUserClaim, SchemataUserRole,
            SchemataUserLogin, SchemataUserToken, SchemataRoleClaim>(
            services.GetRequiredService<IRepository<SchemataUserClaim>>(),
            services.GetRequiredService<IRepository<SchemataUserRole>>(),
            services.GetRequiredService<IRepository<SchemataUserLogin>>(),
            services.GetRequiredService<IRepository<SchemataUserToken>>(),
            Mock.Of<IResourceMutation<SchemataUser>>(), services);
        var options = Options.Create(new IdentityOptions());
        using var users = new SchemataUserManager<SchemataUser>(services, store, options,
            new PasswordHasher<SchemataUser>(), [], [], new UsernameCaseMappedNormalizer(),
            new IdentityErrorDescriber(), NullLogger<SchemataUserManager<SchemataUser>>.Instance);
        var context = new DefaultHttpContext { RequestServices = services };
        var schemes = new Mock<IAuthenticationSchemeProvider>();
        var sign = new SchemataSignInManager<SchemataUser>(users, new HttpContextAccessor { HttpContext = context },
            Mock.Of<IUserClaimsPrincipalFactory<SchemataUser>>(), options, NullLogger<SignInManager<SchemataUser>>.Instance,
            schemes.Object, Mock.Of<IUserConfirmation<SchemataUser>>(),
            new DisabledUserAliasResolver(), [observer.Object]);

        await Assert.ThrowsAsync<UnauthenticatedException>(() => sign.LoginAsync(new LoginRequest {
            Username = userName, Password = "password", UseCookies = true,
        }, new ClaimsPrincipal(), new AdviceContext(services)));

        repository.VerifyNoOtherCalls();
        authentication.Verify(a => a.SignInAsync(It.IsAny<HttpContext>(), It.IsAny<string>(),
            It.IsAny<ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()), Times.Never);
        observer.Verify(o => o.OnSigningInAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<ClaimsPrincipal>(),
            It.IsAny<CancellationToken>()), Times.Never);
        advisor.Verify(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<SchemataUser>(), It.IsAny<LoginRequest>(),
            It.IsAny<IHandledResponse<IdentityResult<ClaimsPrincipal>>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Concurrent_And_Reentrant_Logins_On_Same_Instance_Isolate_Context_And_Result() {
        var store = new Mock<IUserStore<SchemataUser>>();
        var options = Options.Create(new IdentityOptions());
        using var users = new Mock<SchemataUserManager<SchemataUser>>(MockBehavior.Loose, Mock.Of<IServiceProvider>(),
            store.Object, options, new PasswordHasher<SchemataUser>(),
            Array.Empty<IUserValidator<SchemataUser>>(), Array.Empty<IPasswordValidator<SchemataUser>>(),
            new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(),
            NullLogger<SchemataUserManager<SchemataUser>>.Instance).Object;
        var mockedUsers = Mock.Get(users);
        var alice = new SchemataUser { UserName = "alice", CanonicalName = "users/alice" };
        var bob   = new SchemataUser { UserName = "bob", CanonicalName = "users/bob" };
        mockedUsers.Setup(u => u.FindByNameAsync("alice")).ReturnsAsync(alice);
        mockedUsers.Setup(u => u.FindByNameAsync("bob")).ReturnsAsync(bob);
        mockedUsers.Setup(u => u.IsAdministrativelyActiveAsync(It.IsAny<SchemataUser>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        mockedUsers.Setup(u => u.CheckPasswordAsync(It.IsAny<SchemataUser>(), "password")).ReturnsAsync(true);

        var claims = new Mock<IUserClaimsPrincipalFactory<SchemataUser>>();
        claims.Setup(c => c.CreateAsync(It.IsAny<SchemataUser>()))
              .ReturnsAsync((SchemataUser u) => new ClaimsPrincipal(
                  new ClaimsIdentity([new Claim(IdentityClaims.Subject, u.CanonicalName!)], "login")));

        var issued = new System.Collections.Concurrent.ConcurrentDictionary<string, ClaimsPrincipal>();
        var authentication = new Mock<IAuthenticationService>();
        authentication.Setup(a => a.SignInAsync(It.IsAny<HttpContext>(), It.IsAny<string>(),
                          It.IsAny<ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()))
                      .Callback((HttpContext _, string scheme, ClaimsPrincipal p, AuthenticationProperties? _) => {
                          if (scheme == IdentityConstants.BearerScheme) {
                              issued[p.FindFirst(IdentityClaims.Subject)!.Value] = p;
                          }
                      })
                      .Returns(Task.CompletedTask);

        var accessor = new HttpContextAccessor();
        SchemataSignInManager<SchemataUser>? sign = null;
        var innerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loginAdvisor = new Mock<IIdentityLoginAdvisor>();
        loginAdvisor.SetupGet(a => a.Order).Returns(0);
        loginAdvisor.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), It.IsAny<SchemataUser>(),
                        It.IsAny<LoginRequest>(), It.IsAny<IHandledResponse<IdentityResult<ClaimsPrincipal>>>(),
                        It.IsAny<CancellationToken>()))
                    .Returns(async (AdviceContext ctx, SchemataUser u, LoginRequest _,
                                    IHandledResponse<IdentityResult<ClaimsPrincipal>> _, CancellationToken ct) => {
                        if (u.UserName == "alice") {
                            var innerResult = await sign!.LoginAsync(
                                new LoginRequest { Username = "bob", Password = "password" },
                                new ClaimsPrincipal(), ctx, ct);
                            Assert.Equal(IdentityStatus.Success, innerResult.Status);
                            innerStarted.TrySetResult();
                            await releaseInner.Task;
                        }

                        return AdviseResult.Continue;
                    });

        using var services = new ServiceCollection()
                             .AddSingleton(authentication.Object)
                             .AddSingleton(loginAdvisor.Object)
                             .AddSingleton(Options.Create(new SchemataIdentityOptions()))
                             .BuildServiceProvider();
        var schemes = new Mock<IAuthenticationSchemeProvider>();
        sign = new SchemataSignInManager<SchemataUser>(users, accessor, claims.Object, options,
            NullLogger<SignInManager<SchemataUser>>.Instance, schemes.Object,
            Mock.Of<IUserConfirmation<SchemataUser>>(), new DisabledUserAliasResolver(), []);

        var outerTask = Task.Run(async () => {
            try {
                accessor.HttpContext = new DefaultHttpContext { RequestServices = services };
                return await sign.LoginAsync(
                    new LoginRequest { Username = "alice", Password = "password", AcrValues = AuthenticationContextClasses.Password },
                    new ClaimsPrincipal(), new AdviceContext(services));
            } catch (Exception ex) {
                innerStarted.TrySetException(ex);
                throw;
            }
        });

        await innerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var concurrentTask = Task.Run(async () => {
            accessor.HttpContext = new DefaultHttpContext { RequestServices = services };
            return await sign.LoginAsync(
                new LoginRequest { Username = "bob", Password = "password" },
                new ClaimsPrincipal(), new AdviceContext(services));
        });
        Assert.Equal(IdentityStatus.Success, (await concurrentTask).Status);
        releaseInner.SetResult();
        Assert.Equal(IdentityStatus.Success, (await outerTask).Status);

        Assert.Equal("users/alice", issued["users/alice"].FindFirst(IdentityClaims.Subject)?.Value);
        Assert.Equal("users/bob", issued["users/bob"].FindFirst(IdentityClaims.Subject)?.Value);
    }

    [Fact]
    public async Task Recovery_Code_Login_Omits_Otp_Amr_While_Authenticator_Includes_It() {
        var store = new Mock<IUserStore<SchemataUser>>();
        var options = Options.Create(new IdentityOptions());
        using var users = new Mock<SchemataUserManager<SchemataUser>>(MockBehavior.Loose, Mock.Of<IServiceProvider>(),
            store.Object, options, new PasswordHasher<SchemataUser>(),
            Array.Empty<IUserValidator<SchemataUser>>(), Array.Empty<IPasswordValidator<SchemataUser>>(),
            new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(),
            NullLogger<SchemataUserManager<SchemataUser>>.Instance).Object;
        var mockedUsers = Mock.Get(users);
        var user = new SchemataUser { UserName = "alice", CanonicalName = "users/alice" };
        mockedUsers.Setup(u => u.FindByNameAsync("alice")).ReturnsAsync(user);
        mockedUsers.Setup(u => u.IsAdministrativelyActiveAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        mockedUsers.Setup(u => u.CheckPasswordAsync(user, "password")).ReturnsAsync(true);
        mockedUsers.SetupGet(u => u.SupportsUserTwoFactor).Returns(true);
        mockedUsers.Setup(u => u.GetTwoFactorEnabledAsync(user)).ReturnsAsync(true);
        mockedUsers.Setup(u => u.GetValidTwoFactorProvidersAsync(user))
                   .ReturnsAsync([options.Value.Tokens.AuthenticatorTokenProvider]);
        mockedUsers.Setup(u => u.RedeemTwoFactorRecoveryCodeAsync(user, "recovery-code"))
                   .ReturnsAsync(PlatformResult.Success);
        mockedUsers.Setup(u => u.VerifyTwoFactorTokenAsync(user, options.Value.Tokens.AuthenticatorTokenProvider, "123456"))
                   .ReturnsAsync(true);

        var claims = new Mock<IUserClaimsPrincipalFactory<SchemataUser>>();
        claims.Setup(c => c.CreateAsync(user))
              .Returns(() => Task.FromResult(new ClaimsPrincipal(new ClaimsIdentity([new Claim(IdentityClaims.Subject, "users/alice")], "login"))));

        ClaimsPrincipal? stamped = null;
        var authentication = new Mock<IAuthenticationService>();
        authentication.Setup(a => a.AuthenticateAsync(It.IsAny<HttpContext>(), It.IsAny<string>()))
                      .ReturnsAsync(AuthenticateResult.NoResult());
        authentication.Setup(a => a.SignInAsync(It.IsAny<HttpContext>(), IdentityConstants.BearerScheme,
                          It.IsAny<ClaimsPrincipal>(), It.IsAny<AuthenticationProperties>()))
                      .Callback((HttpContext _, string _, ClaimsPrincipal p, AuthenticationProperties? _) => stamped = p)
                      .Returns(Task.CompletedTask);

        using var services = new ServiceCollection()
                             .AddSingleton(authentication.Object)
                             .AddSingleton(Options.Create(new SchemataIdentityOptions()))
                             .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var sign = new SchemataSignInManager<SchemataUser>(users, new HttpContextAccessor { HttpContext = context },
            claims.Object, options, NullLogger<SignInManager<SchemataUser>>.Instance,
            Mock.Of<IAuthenticationSchemeProvider>(), Mock.Of<IUserConfirmation<SchemataUser>>(),
            new DisabledUserAliasResolver(), []);

        var recovery = await sign.LoginAsync(new LoginRequest {
            Username = "alice", Password = "password", TwoFactorRecoveryCode = "recovery-code",
        }, new ClaimsPrincipal(), new AdviceContext(services));
        Assert.Equal(IdentityStatus.Success, recovery.Status);
        Assert.Equal("""["pwd","mfa"]""", stamped?.FindFirst("amr")?.Value);

        var totp = await sign.LoginAsync(new LoginRequest {
            Username = "alice", Password = "password", TwoFactorCode = "123456",
        }, new ClaimsPrincipal(), new AdviceContext(services));
        Assert.Equal(IdentityStatus.Success, totp.Status);
        Assert.Equal("""["pwd","otp","mfa"]""", stamped?.FindFirst("amr")?.Value);
    }
}
