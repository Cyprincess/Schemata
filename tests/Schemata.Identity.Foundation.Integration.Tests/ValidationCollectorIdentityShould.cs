#nullable enable

using System.Collections.Generic;
using System.Linq;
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
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Identity.Foundation.Services;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Models;
using Schemata.Identity.Foundation.Integration.Tests.Fixtures;
using Schemata.Dispatch;
using Schemata.Validation.Skeleton.Advisors;
using Xunit;

namespace Schemata.Identity.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ValidationCollectorIdentityShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Standalone_Registration_Collector_Prevents_Creating_A_User(bool unrelatedValidation) {
        using var host = new IdentityHandlerTestHost(services => {
            services.AddSingleton<IValidationAdvisor<RegisterRequest>>(new UsernameCollector<RegisterRequest>(Operations.Create));
            if (unrelatedValidation) services.AddRequestValidation<OtherRequest, string>(Operations.Create);
        });

        var error = await Assert.ThrowsAsync<ValidationException>(() => host.Handler.RegisterAsync(
            new RegisterRequest { Username = "alice", Password = "password" }, new ClaimsPrincipal()));

        AssertUsernameRejected(error);
        host.Users.Verify(users => users.CreateAsync(It.IsAny<SchemataUser>(), It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Standalone_Login_Collector_Prevents_Looking_Up_Credentials(bool unrelatedValidation) {
        using var host = new IdentityHandlerTestHost();
        var services = new ServiceCollection();
        services.AddSingleton<IValidationAdvisor<LoginRequest>>(new UsernameCollector<LoginRequest>(Operations.Authenticate));
        if (unrelatedValidation) services.AddRequestValidation<OtherRequest, string>(Operations.Create);
        using var provider = services.BuildServiceProvider();
        var signIn = new SchemataSignInManager<SchemataUser>(
            host.Users.Object, new HttpContextAccessor(), Mock.Of<IUserClaimsPrincipalFactory<SchemataUser>>(),
            Options.Create(host.Users.Object.Options), NullLogger<SignInManager<SchemataUser>>.Instance,
            Mock.Of<IAuthenticationSchemeProvider>(), Mock.Of<IUserConfirmation<SchemataUser>>(),
            new DisabledUserAliasResolver());

        var error = await Assert.ThrowsAsync<ValidationException>(() => signIn.LoginAsync(
            new LoginRequest { Username = "alice", Password = "password" }, new ClaimsPrincipal(), new AdviceContext(provider)));

        AssertUsernameRejected(error);
        host.Users.Verify(users => users.FindByNameAsync(It.IsAny<string>()), Times.Never);
    }

    private static void AssertUsernameRejected(ValidationException error) {
        var violation = Assert.Single(Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!);
        Assert.Equal("username", violation.Field);
        Assert.Equal("USERNAME_REJECTED", violation.Reason);
    }

    private sealed class UsernameCollector<T>(Operations expectedOperation) : IValidationAdvisor<T>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, Operations operation, T request,
            IList<ErrorFieldViolation> errors, CancellationToken ct = default) {
            if (operation == expectedOperation) errors.Add(new() { Field = "username", Reason = "USERNAME_REJECTED" });
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed record OtherRequest : IRequest<string>;
}
