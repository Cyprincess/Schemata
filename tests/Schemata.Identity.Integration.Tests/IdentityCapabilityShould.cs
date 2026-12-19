using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Identity.Foundation.Commands;
using Schemata.Identity.Integration.Tests.Fixtures;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Messaging.Skeleton;
using Xunit;

namespace Schemata.Identity.Integration.Tests;

public class IdentityCapabilityShould
{
    [Theory]
    [InlineData("false")]
    [InlineData("repeat")]
    public async Task Dispatch_Registration_To_Consumer_Handler_When_Installed_Separately(string registration) {
        var handler = new ConsumerRegistrationHandler();

        using var baseline = new WebAppFactory();
        using var factory = baseline.WithWebHostBuilder(builder => {
            builder.UseSetting("Identity:Registration", registration);
            builder.ConfigureTestServices(services =>
                services.Replace(ServiceDescriptor.Scoped<IRequestHandler<RegisterUserRequest<SchemataUser>, IdentityResult<ClaimsPrincipal>>>(_ => handler)));
        });
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/Authenticate/Register",
            new { email_address = "new@example.com", password = "Password123!" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("new@example.com", handler.Email);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Omit_Registration_When_Its_Implementation_Is_Not_Installed() {
        using var baseline = new WebAppFactory();
        using var factory  = baseline.WithWebHostBuilder(builder => builder.UseSetting("Identity:Registration", "false"));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/Authenticate/Register", new { email = "new@example.com", password = "Password123!" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var login = await client.PostAsJsonAsync("/Authenticate/Login", new { username = "missing@example.com", password = "Password123!" });
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
    }

    private sealed class ConsumerRegistrationHandler : IRequestHandler<RegisterUserRequest<SchemataUser>, IdentityResult<ClaimsPrincipal>>
    {
        public int Calls { get; private set; }

        public string? Email { get; private set; }

        public Task<IdentityResult<ClaimsPrincipal>> HandleAsync(
            RegisterUserRequest<SchemataUser> request, AdviceContext advice, CancellationToken ct
        ) {
            Calls++;
            Email = request.Request.EmailAddress;
            return Task.FromResult(IdentityResult<ClaimsPrincipal>.Challenge());
        }
    }
}
